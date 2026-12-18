using System.Collections.Concurrent;
using System.Net;
using Yaparr.Identity;

namespace Yaparr.Transport;

public sealed class PeerNetwork : IDisposable
{
    public const byte RelayChannel = 2;
    private const byte RelayTo = 1, RelayFrom = 2;
    private const int IdLength = 32;

    /// <summary>What goes in front of a datagram sent through a member: which way it goes, and the other end's id.</summary>
    internal const int RelayWrapping = 1 + IdLength;
    private const int MaxTransportConnections = 256;

    // Connections started by a hello have to prove they hold their key before they count (see PeerConnection). Until then they are kept
    // in small numbers, and only so many new ones are taken from one address.
    private const int MaxProvisional = 64, MaxProvisionalPerAddress = 4, MaxNewInboundPerWindow = 30;
    private static readonly long InboundWindowMs = 10_000;
    private readonly object _inboundGate = new();
    private readonly Dictionary<System.Net.IPAddress, (int Count, long Start)> _inboundBudget = new();

    /// <summary>How many connections started by someone else are waiting to prove they hold their key.</summary>
    internal int ProvisionalCount => _byEndPoint.Values.Count(c => c.IsProvisional);

    /// <summary>
    /// A reverse proxy forwards to us, so many people arrive from its one local address: what one local address may do is then what all may.
    /// </summary>
    internal bool SharesProxyAddress { get; set; }

    internal static bool IsLocalAddress(System.Net.IPAddress a)
    {
        if (System.Net.IPAddress.IsLoopback(a)) return true;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (a.GetAddressBytes()[0] & 0xFE) == 0xFC;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    internal bool AllowNewInbound(IPEndPoint from)
    {
        bool proxy = SharesProxyAddress && IsLocalAddress(from.Address);
        int perAddress = proxy ? MaxProvisional : MaxProvisionalPerAddress;
        int perWindow = proxy ? MaxNewInboundPerWindow * 4 : MaxNewInboundPerWindow;
        int provisional = 0, sameAddress = 0;
        foreach (var other in _byEndPoint.Values)
            if (other.IsProvisional) { provisional++; if (other.RemoteEndPoint.Address.Equals(from.Address)) sameAddress++; }
        if (provisional >= MaxProvisional || sameAddress >= perAddress) return false;

        // Each new hello costs a signature check and a key agreement, so one address gets only so many in a while.
        long now = Environment.TickCount64;
        lock (_inboundGate)
        {
            if (_inboundBudget.Count > 4096) _inboundBudget.Clear();
            _inboundBudget.TryGetValue(from.Address, out var used);
            if (now - used.Start > InboundWindowMs) used = (0, now);
            if (used.Count >= perWindow) return false;
            _inboundBudget[from.Address] = (used.Count + 1, used.Start);
        }
        return true;
    }

    private readonly PeerIdentity _identity;
    private readonly UdpMux _mux;
    private readonly PeerNetworkOptions _options;
    private readonly byte[] _instance = System.Security.Cryptography.RandomNumberGenerator.GetBytes(PeerConnection.InstanceIdLength);
    private readonly ConcurrentDictionary<IPEndPoint, PeerConnection> _byEndPoint = new();
    private readonly ConcurrentDictionary<PeerId, PeerConnection> _byPeer = new();
    // Connections through another member, by (the person at the far end, the member in between). More than one
    // can exist for a person: the one in use, and a standby through a different member, ready to take over.
    private readonly ConcurrentDictionary<(PeerId Target, PeerId Relay), PeerConnection> _relayed = new();
    private readonly ConcurrentDictionary<PeerId, PeerConnection> _standby = new();
    private readonly ConcurrentDictionary<IPEndPoint, PeerId> _endpointOwner = new();
    private readonly ConcurrentDictionary<byte, DataReceivedHandler> _channels = new();
    private readonly object _relayGate = new();
    private readonly RelayBudget _budget;
    private readonly PeerNetworkOptions _relayedOptions;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _timer;

    public PeerNetwork(PeerIdentity identity, UdpMux mux, PeerNetworkOptions? options = null)
    {
        _identity = identity;
        _mux = mux;
        _options = options ?? new PeerNetworkOptions();
        _relayedOptions = _options.ForRelayedPaths();
        _budget = new RelayBudget(_options.RelayBytesPerSecond, _options.RelayBytesPerSender, _options.MaxRelayedPairs, Environment.TickCount64);
        _channels[RelayChannel] = OnRelayFrame;
        _mux.AddHandler(HandlePacket);
        _timer = Task.Run(TimerLoopAsync);
    }

    public IEnumerable<PeerConnection> Connections => _byPeer.Values;

    public event Action<PeerConnection>? ConnectionEstablished;

    public event Action<PeerConnection>? ConnectionClosed;

    /// <summary>The connection in use was lost and a standby took over: (the lost connection, the one now in use). No close or establish event is raised for the person.</summary>
    public event Action<PeerConnection, PeerConnection>? ConnectionPromoted;

    /// <summary>A standby path through another member is now ready.</summary>
    public event Action<PeerConnection>? StandbyReady;

    /// <summary>A connection we started was closed before the other side proved who it was (nobody answered, or it timed out).</summary>
    public event Action<IPEndPoint, string?>? ConnectFailed;

    /// <summary>A device was turned away for not doing post-quantum key exchange: (the device, its account).</summary>
    public event Action<PeerId, PeerId>? RefusedClassical;

    /// <summary>Turn away connections without post-quantum key exchange. Turning it on also closes the ones there are.</summary>
    public bool RequirePostQuantum
    {
        get => _options.RequirePostQuantum;
        set
        {
            _options.RequirePostQuantum = value;
            if (!value) return;
            // The spare and relayed paths first, so that none of them takes over from a direct one as it closes.
            foreach (var conn in _relayed.Values.Concat(_byEndPoint.Values).ToList())
            {
                if (conn.State != ConnectionState.Established || conn.IsPostQuantum || conn.RemoteId is not { } device) continue;
                RefusedClassical?.Invoke(device, conn.RemoteAccount ?? device);
                conn.Close(notifyPeer: true);
            }
        }
    }

    public Func<PeerConnection, PeerConnection, bool>? RelayForwardPolicy { get; set; }

    /// <summary>
    /// Asked for each frame to be forwarded (from, to, bytes): true takes it from an allowance outside the relay's own caps, which are far too
    /// small for a picture. Unset, or false, and the caps apply.
    /// </summary>
    internal Func<PeerId, PeerId, int, bool>? RelayStreamAllowance { get; set; }

    public Func<PeerConnection, PeerId, bool>? RelayedAcceptPolicy { get; set; }

    /// <summary>
    /// Says whether a direct connection runs through a shared, limited server (a TURN relay). A path through
    /// another member is preferred over such a connection, so the server is only used when nothing better exists.
    /// </summary>
    public Func<PeerConnection, bool>? IsMetered { get; set; }

    /// <summary>What this node has forwarded for other members, and what it refused to because of its limits.</summary>
    public RelayStats RelayStats => _budget.Stats(Environment.TickCount64);

    /// <summary>Sizes what is forwarded for others, in all and for any one member, in bytes per second.</summary>
    internal void SetRelayLimits(int bytesPerSecond, int bytesPerSender) => _budget.SetRates(bytesPerSecond, bytesPerSender);

    /// <summary>Who answered when we last connected straight to this address, if anyone did.</summary>
    public PeerId? OwnerOf(IPEndPoint endPoint) => _endpointOwner.TryGetValue(endPoint, out var owner) ? owner : null;

    public PeerConnection? Get(PeerId peer) => _byPeer.TryGetValue(peer, out var c) ? c : null;

    public void RegisterChannel(byte channel, DataReceivedHandler handler)
    {
        if (channel == RelayChannel) throw new ArgumentException("Channel is reserved for relaying.", nameof(channel));
        if (!_channels.TryAdd(channel, handler)) throw new InvalidOperationException($"Channel {channel} is already registered.");
    }

    public PeerConnection Connect(IPEndPoint endPoint, PeerId? expected = null)
    {
        if (_byEndPoint.TryGetValue(endPoint, out var existing) && existing.State != ConnectionState.Closed) return existing;
        if (_endpointOwner.TryGetValue(endPoint, out var owner) && _byPeer.TryGetValue(owner, out var live) &&
            live.State == ConnectionState.Established && (expected == null || expected == owner)) return live;
        var conn = new PeerConnection(_identity, endPoint, expected, (packet, to) => _mux.Send(packet, to), _options, _instance);
        Hook(conn);
        _byEndPoint[endPoint] = conn;
        return conn;
    }

    // Port guessing (GuessPorts): how far above and below the known port, how many hellos at a time, how often, for how long, and how many peers at once.
    internal const int GuessAbove = 256, GuessBelow = 64, GuessBatch = 32;
    internal static readonly TimeSpan GuessStep = TimeSpan.FromMilliseconds(100), GuessFor = TimeSpan.FromSeconds(15);
    private const int MaxGuessing = 2;
    private int _guessing;

    /// <summary>
    /// The ports to try for a peer behind a strict router, nearest first: its router usually picks the next free port, so those just above the one
    /// it used last come first, then a few below. The known port itself is left out (the connection sends there anyway).
    /// </summary>
    internal static IEnumerable<int> GuessedPorts(int known)
    {
        for (int step = 1; step <= GuessAbove; step++)
        {
            if (known + step <= 65535) yield return known + step;
            if (step <= GuessBelow && known - step >= 1024) yield return known - step;
        }
    }

    /// <summary>
    /// Sends <paramref name="conn"/>'s hello to the ports around its address as well, a batch at a time, until the peer is connected (by this or any
    /// other connection), the connection gives up, or <see cref="GuessFor"/> has passed. About 320 small packets a second while it lasts, to one
    /// address, and only two peers at a time. When the peer answered from a guessed port it arrives as a new connection from there; the original one
    /// is then closed quietly.
    /// </summary>
    public void GuessPorts(PeerConnection conn, PeerId target, CancellationToken ct = default)
    {
        if (conn.IsRelayed || conn.State != ConnectionState.Connecting) return;
        if (Interlocked.Increment(ref _guessing) > MaxGuessing) { Interlocked.Decrement(ref _guessing); return; }
        var around = conn.RemoteEndPoint;
        var ports = GuessedPorts(around.Port).Select(p => new IPEndPoint(around.Address, p)).ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                long until = Environment.TickCount64 + (long)GuessFor.TotalMilliseconds;
                int next = 0;
                while (Environment.TickCount64 < until && !ct.IsCancellationRequested)
                {
                    if (Get(target) is { State: ConnectionState.Established }) break;
                    if (!conn.SendHelloTo(ports.Skip(next).Take(GuessBatch))) break;
                    next = (next + GuessBatch) % ports.Length;
                    await Task.Delay(GuessStep, ct).ConfigureAwait(false);
                }
                // Reached from a guessed port: that is the connection now, and this one would only time out.
                if (Get(target) is { State: ConnectionState.Established } live && !ReferenceEquals(live, conn) && conn.State == ConnectionState.Connecting)
                    conn.Close(notifyPeer: false);
            }
            catch (OperationCanceledException) { }
            finally { Interlocked.Decrement(ref _guessing); }
        });
    }

    /// <summary>
    /// Sends a hello to each of the <paramref name="ports"/> at <paramref name="address"/>, in that order and one each, for the meeting of two strict routers
    /// (<see cref="PortPunch"/>); the order matters, since each hello is a new destination and gets the router's next port. The first to be answered from the
    /// port that was aimed at becomes the connection. Returns the connection that sent them, which is still waiting if nothing answered (close it then).
    /// </summary>
    internal PeerConnection? Punch(PeerId target, IPAddress address, IReadOnlyList<int> ports)
    {
        if (ports.Count == 0) return null;
        var endPoints = ports.Select(p => new IPEndPoint(address, p)).ToList();
        var conn = Connect(endPoints[0], target);
        if (conn.State != ConnectionState.Connecting) return null;
        conn.SendHelloTo(endPoints);
        return conn;
    }

    public PeerConnection ConnectVia(PeerConnection relay, PeerId target)
    {
        if (relay.IsRelayed || relay.State != ConnectionState.Established || relay.RemoteId is not { } relayId)
            throw new InvalidOperationException("A relay must be an established direct connection.");

        lock (_relayGate)
        {
            var existing = _relayed.Where(kv => kv.Key.Target == target && kv.Value.State != ConnectionState.Closed).Select(kv => kv.Value).FirstOrDefault();
            return existing ?? CreateRelayed(relay, relayId, target);
        }
    }

    /// <summary>
    /// Whether to keep a spare path through a member beside a direct connection to this person. Unset means no: spare paths are then only
    /// kept for connections that already run through a member.
    /// </summary>
    internal Func<PeerId, bool>? KeepDirectStandby { get; set; }

    /// <summary>Gives up the spare beside a direct connection, which is then judged as before.</summary>
    internal void DropDirectStandby(PeerId peer)
    {
        if (!_byPeer.TryGetValue(peer, out var primary) || primary.IsRelayed || !_standby.TryRemove(peer, out var spare)) return;
        primary.Watch = null;
        spare.Close(notifyPeer: true);
    }

    /// <summary>Forgets who answered at this address, so that it is dialled again although that person is connected another way.</summary>
    internal void ForgetOwner(IPEndPoint endPoint) => _endpointOwner.TryRemove(endPoint, out _);

    private bool MayBackUp(PeerConnection direct, PeerId peer) => IsMetered?.Invoke(direct) != true && KeepDirectStandby?.Invoke(peer) == true;

    public bool HasStandby(PeerId peer) => _standby.TryGetValue(peer, out var c) && c.State != ConnectionState.Closed;

    /// <summary>
    /// Opens a second path to someone we reach through a member, this time through a different member, or (where
    /// <see cref="KeepDirectStandby"/> says so) to someone we reach directly. If the first path is lost, this one takes over
    /// without a new handshake. Null if there is nothing to back up.
    /// </summary>
    public PeerConnection? ConnectStandby(PeerConnection relay, PeerId target)
    {
        if (relay.IsRelayed || relay.State != ConnectionState.Established || relay.RemoteId is not { } relayId) return null;
        lock (_relayGate)
        {
            if (!_byPeer.TryGetValue(target, out var primary) || primary.State != ConnectionState.Established
                || primary.RelayedVia == relayId || relayId == target || (!primary.IsRelayed && !MayBackUp(primary, target))) return null;
            if (_relayed.TryGetValue((target, relayId), out var existing) && existing.State != ConnectionState.Closed) return existing;
            return CreateRelayed(relay, relayId, target);
        }
    }

    private PeerConnection CreateRelayed(PeerConnection relay, PeerId relayId, PeerId target)
    {
        var conn = new PeerConnection(_identity, relay.RemoteEndPoint, target,
            (packet, _) => SendViaRelay(relay, target, packet), _relayedOptions, _instance, relayedVia: relayId);
        Hook(conn);
        _relayed[(target, relayId)] = conn;
        return conn;
    }

    private void Hook(PeerConnection conn)
    {
        conn.Connected += OnConnected;
        conn.Closed += OnClosed;
        conn.DataReceived += OnData;
        conn.Refused += (device, account) => RefusedClassical?.Invoke(device, account);
    }

    private static void SendViaRelay(PeerConnection relay, PeerId target, byte[] packet)
    {
        var frame = new byte[1 + IdLength + packet.Length];
        frame[0] = RelayTo;
        Convert.FromHexString(target.Value).CopyTo(frame, 1);
        packet.CopyTo(frame, 1 + IdLength);
        try { relay.SendUnreliable(RelayChannel, frame); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) {  }
    }

    private void OnRelayFrame(PeerConnection from, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        if (reliable || from.IsRelayed || from.RemoteId is not { } fromId || data.Length < 1 + IdLength + 2) return;
        var peerBytes = data.Span.Slice(1, IdLength);
        var peer = new PeerId(Convert.ToHexString(peerBytes).ToLowerInvariant());
        var payload = data[(1 + IdLength)..];

        switch (data.Span[0])
        {
            case RelayTo:
                if (Get(peer) is { IsRelayed: false, State: ConnectionState.Established } dst
                    && RelayForwardPolicy?.Invoke(from, dst) == true
                    && _budget.TryForward(fromId.Value, peer.Value, data.Length, Environment.TickCount64,
                        RelayStreamAllowance is { } allowance ? bytes => allowance(fromId, peer, bytes) : null))
                {
                    var frame = new byte[data.Length];
                    frame[0] = RelayFrom;
                    Convert.FromHexString(fromId.Value).CopyTo(frame, 1);
                    payload.Span.CopyTo(frame.AsSpan(1 + IdLength));
                    try { dst.SendUnreliable(RelayChannel, frame); } catch (InvalidOperationException) { }
                }
                break;

            case RelayFrom:
                DeliverRelayed(from, fromId, peer, payload);
                break;
        }
    }

    private void DeliverRelayed(PeerConnection relay, PeerId relayId, PeerId origin, ReadOnlyMemory<byte> payload)
    {
        PeerConnection? conn;
        lock (_relayGate)
        {
            _relayed.TryGetValue((origin, relayId), out conn);
            if (conn != null && conn.State == ConnectionState.Closed) conn = null;
            if (conn == null)
            {
                if (payload.Span[0] != PeerConnection.Magic || payload.Span[1] != 1) return;
                // A direct connection stands, unless it runs through the shared server, which this may replace, or we keep a spare beside it.
                if (Get(origin) is { IsRelayed: false } direct && IsMetered?.Invoke(direct) != true && !MayBackUp(direct, origin)) return;
                if (RelayedAcceptPolicy?.Invoke(relay, origin) != true) return;
                conn = CreateRelayed(relay, relayId, origin);
                conn.Inbound = true;
                conn.OnDatagram(payload.Span);
                if (conn.State == ConnectionState.Connecting && !conn.HasCandidate) conn.Dispose();
                return;
            }
        }
        conn.OnDatagram(payload.Span);
    }

    private bool HandlePacket(ReadOnlyMemory<byte> packet, IPEndPoint from)
    {
        if (packet.Length < 2 || packet.Span[0] != PeerConnection.Magic) return false;

        if (_byEndPoint.TryGetValue(from, out var conn) && conn.State != ConnectionState.Closed)
        {
            conn.OnDatagram(packet.Span);
            return true;
        }

        // Anyone can start a connection, so only so many are kept at once. Real members are a handful.
        if (_options.AcceptIncoming && packet.Span[1] == 1 && _byEndPoint.Count < MaxTransportConnections && AllowNewInbound(from))
        {
            var inbound = new PeerConnection(_identity, from, null, (p, to) => _mux.Send(p, to), _options, _instance) { Inbound = true };
            Hook(inbound);
            _byEndPoint[from] = inbound;
            inbound.OnDatagram(packet.Span);
            // A hello that did not check out leaves nothing; one that did waits for its key to be proved.
            if (inbound.State == ConnectionState.Connecting && !inbound.HasCandidate) inbound.Dispose();
        }
        return true;
    }

    private void OnConnected(PeerConnection conn)
    {
        var id = conn.RemoteId!.Value;
        if (!conn.IsRelayed) _endpointOwner[conn.RemoteEndPoint] = id;
        if (_byPeer.TryGetValue(id, out var existing) && !ReferenceEquals(existing, conn) && existing.State == ConnectionState.Established)
        {
            // If an instance we already replaced comes back (the same identity running twice, say), stop swapping:
            // keep the one that is alive and let the other go quietly, so it does not redial at once.
            if (IsRetired(id, conn) && Environment.TickCount64 - existing.LastReceivedAt <= 15_000) { conn.Close(notifyPeer: false); return; }
            if (IsStandbyFor(conn, existing))
            {
                // A second path through a different member, while the first works: keep it warm instead of choosing.
                if (_standby.TryGetValue(id, out var held) && held.State == ConnectionState.Established && !ReferenceEquals(held, conn))
                {
                    conn.Close(notifyPeer: true);
                    return;
                }
                _standby[id] = conn;
                if (!existing.IsRelayed) existing.Watch = _relayedOptions;
                StandbyReady?.Invoke(conn);
                return;
            }
            if (!Prefer(conn, existing)) { conn.Close(notifyPeer: true); return; }
            Retire(id, existing);
            // Put the new one in place first, so closing the old one is not mistaken for losing the person.
            _byPeer[id] = conn;
            existing.Close(notifyPeer: true);
        }
        // A direct connection, or a better one, makes the spare path pointless.
        if (_standby.TryRemove(id, out var spare) && !ReferenceEquals(spare, conn)) spare.Close(notifyPeer: true);
        _byPeer[id] = conn;
        ConnectionEstablished?.Invoke(conn);
    }

    // A path through a member beside another one (through a different member, or direct), the first one healthy and from the same app run of the other person.
    private bool IsStandbyFor(PeerConnection candidate, PeerConnection current) =>
        candidate.IsRelayed && candidate.RelayedVia != current.RelayedVia && (current.IsRelayed || MayBackUp(current, candidate.RemoteId!.Value))
        && Environment.TickCount64 - current.LastReceivedAt <= 15_000
        && (candidate.RemoteInstance == null || current.RemoteInstance == null || candidate.RemoteInstance.AsSpan().SequenceEqual(current.RemoteInstance));

    // App instances of a peer that were pushed out by a newer one. A restarted peer never comes back as its old
    // instance, so an old instance that reappears means two copies are running and fighting over the slot.
    private readonly ConcurrentDictionary<string, long> _retired = new();
    private const long RetiredMs = 60_000;

    private static string InstanceKey(PeerId id, byte[]? instance) => id.Value + ":" + (instance == null ? "" : Convert.ToHexString(instance));

    private void Retire(PeerId id, PeerConnection old)
    {
        long now = Environment.TickCount64;
        foreach (var dead in _retired.Where(kv => now - kv.Value > RetiredMs).Select(kv => kv.Key).ToList()) _retired.TryRemove(dead, out _);
        if (old.RemoteInstance != null) _retired[InstanceKey(id, old.RemoteInstance)] = now;
    }

    private bool IsRetired(PeerId id, PeerConnection candidate) =>
        candidate.RemoteInstance != null && _retired.TryGetValue(InstanceKey(id, candidate.RemoteInstance), out var at)
        && Environment.TickCount64 - at < RetiredMs;

    private bool Prefer(PeerConnection candidate, PeerConnection current)
    {
        if (candidate.IsRelayed != current.IsRelayed)
        {
            // A path through another member beats one through the shared server; otherwise direct beats relayed.
            var direct = candidate.IsRelayed ? current : candidate;
            if (IsMetered?.Invoke(direct) == true) return candidate.IsRelayed;
            return !candidate.IsRelayed;
        }
        if (Environment.TickCount64 - current.LastReceivedAt > 15_000) return true;
        // A different app run of the same peer: the old session belongs to a process that no longer exists.
        if (candidate.RemoteInstance != null && current.RemoteInstance != null
            && !candidate.RemoteInstance.AsSpan().SequenceEqual(current.RemoteInstance)) return true;
        return candidate.SessionId.AsSpan().SequenceCompareTo(current.SessionId) < 0;
    }

    private void OnClosed(PeerConnection conn)
    {
        _byEndPoint.TryRemove(new KeyValuePair<IPEndPoint, PeerConnection>(conn.RemoteEndPoint, conn));
        if (conn.IsRelayed && conn.Expected is { } target && conn.RelayedVia is { } via)
            _relayed.TryRemove(new KeyValuePair<(PeerId, PeerId), PeerConnection>((target, via), conn));

        if (conn.RemoteId is not { } id)
        {
            if (!conn.IsRelayed) ConnectFailed?.Invoke(conn.RemoteEndPoint, conn.CloseReason);
            return;
        }
        if (_standby.TryRemove(new KeyValuePair<PeerId, PeerConnection>(id, conn)) && _byPeer.TryGetValue(id, out var unbacked)) unbacked.Watch = null;

        // Ending the connection in use on purpose ends the person's spare with it, so it cannot take over.
        if (conn.EndedOnPurpose && _byPeer.TryGetValue(id, out var ended) && ReferenceEquals(ended, conn) && _standby.TryRemove(id, out var unwanted))
            unwanted.Close(notifyPeer: true);

        // The member in the middle is gone: everything that ran through it goes too (a standby may be one of them).
        if (!conn.IsRelayed)
            foreach (var r in _relayed.Values.Where(r => r.RelayedVia == id).ToList()) r.CloseAsLost();

        // The connection in use is lost but a standby is ready and was heard from lately: switch without anyone noticing.
        if (_byPeer.TryGetValue(id, out var current) && ReferenceEquals(current, conn)
            && _standby.TryGetValue(id, out var spare) && spare.State == ConnectionState.Established
            && Environment.TickCount64 - spare.LastReceivedAt < 10_000
            && _standby.TryRemove(new KeyValuePair<PeerId, PeerConnection>(id, spare))
            && _byPeer.TryUpdate(id, spare, conn))
        {
            ConnectionPromoted?.Invoke(conn, spare);
            return;
        }

        bool wasLive = _byPeer.TryRemove(new KeyValuePair<PeerId, PeerConnection>(id, conn));
        if (wasLive) ConnectionClosed?.Invoke(conn);
    }

    private void OnData(PeerConnection conn, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        if (_channels.TryGetValue(channel, out var handler)) handler(conn, channel, data, reliable);
    }

    private async Task TimerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                long now = Environment.TickCount64;
                foreach (var conn in _byEndPoint.Values.Concat(_relayed.Values))
                {
                    conn.Proxied = SharesProxyAddress && conn.Inbound && IsLocalAddress(conn.RemoteEndPoint.Address);
                    try { conn.Tick(now); }
                    catch (Exception ex) { _mux.Log?.Invoke($"tick error for {conn.RemoteEndPoint}: {ex.Message}"); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        // Paths through members first: once the connection to a member is closed, nothing can be said through them.
        foreach (var conn in _relayed.Values.Concat(_byEndPoint.Values).ToList()) conn.Close();
    }
}
