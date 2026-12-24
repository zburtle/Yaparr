using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Yaparr.Identity;

namespace Yaparr.Transport;

public enum ConnectionState { Connecting, Established, Closed }

public sealed class PeerNetworkOptions
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan HelloInterval { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(35);
    public TimeSpan UnackedTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public bool AcceptIncoming { get; init; } = true;

    /// <summary>
    /// The same settings for a connection that runs through another member: it checks more often, so that when the
    /// member in between disappears without saying goodbye, both ends notice in seconds and move to another path.
    /// </summary>
    internal PeerNetworkOptions ForRelayedPaths() => new()
    {
        ConnectTimeout = ConnectTimeout,
        HelloInterval = HelloInterval,
        KeepAliveInterval = KeepAliveInterval < TimeSpan.FromSeconds(4) ? KeepAliveInterval : TimeSpan.FromSeconds(4),
        IdleTimeout = IdleTimeout < TimeSpan.FromSeconds(15) ? IdleTimeout : TimeSpan.FromSeconds(15),
        UnackedTimeout = UnackedTimeout,
        AcceptIncoming = AcceptIncoming,
        RelayBytesPerSecond = RelayBytesPerSecond,
        RelayBytesPerSender = RelayBytesPerSender,
        MaxRelayedPairs = MaxRelayedPairs,
        PostQuantum = PostQuantum,
        _requirePostQuantum = _requirePostQuantum,   // the same switch, so turning it on holds for both
    };

    private StrongBox<bool> _requirePostQuantum = new();

    /// <summary>Whether a session without ML-KEM is turned away. May be changed while connections run.</summary>
    internal bool RequirePostQuantum
    {
        get => Volatile.Read(ref _requirePostQuantum.Value);
        set => Volatile.Write(ref _requirePostQuantum.Value, value);
    }

    /// <summary>
    /// Whether ML-KEM is added to each connection's keys when the other end can too (see <c>docs/post-quantum.md</c>). Off only in tests, to be an older version.
    /// </summary>
    internal bool PostQuantum { get; init; } = true;

    /// <summary>The most this node forwards for other members, in bytes per second (the default is about 2 Mbit/s).</summary>
    public int RelayBytesPerSecond { get; init; } = 256 * 1024;

    /// <summary>The most it forwards for any one member (about 770 kbit/s, enough for a dozen voice streams).</summary>
    public int RelayBytesPerSender { get; init; } = 96 * 1024;

    /// <summary>How many pairs of members it relays between at the same time.</summary>
    public int MaxRelayedPairs { get; init; } = 24;
}

public delegate void DataReceivedHandler(PeerConnection connection, byte channel, ReadOnlyMemory<byte> data, bool reliable);

public sealed class PeerConnection : IDisposable
{
    internal const byte Magic = 0xA7;
    private const byte PacketHello = 1, PacketData = 2;
    private const byte FrameUnreliable = 1, FrameReliable = 2, FrameAck = 3, FramePing = 4, FrameClose = 5, FrameKemOffer = 6, FrameKemReply = 7;

    // The byte after FramePing that says what the sender can do. Older versions take a ping of any length and read no further.
    private const byte PingCanMlKem = 1;
    // A ping's flags also say that this end answers a probe (PingAnswers), and ask the other end to answer now (PingProbe). An older version reads only
    // PingCanMlKem and ignores the rest, so it never answers; see Probe.
    private const byte PingAnswers = 2, PingProbe = 4;

    // An ML-KEM key or ciphertext goes in two frames: a relayed connection carries each inside another's datagram, which has room for this much of it.
    private const int KemPartLength = 1000;
    private const byte ProtocolVersion = 2;
    private static readonly byte[] HelloContext = Encoding.ASCII.GetBytes("yaparr-hello-v2");
    public const int InstanceIdLength = 8;

    public const int MaxUnreliablePayload = 1100;

    /// <summary>
    /// The most an unreliable payload can be and still go through a member: there the whole datagram travels inside one to the member, with the
    /// target's id in front (<see cref="PeerNetwork.RelayWrapping"/>), and a bigger one is not sent at all. Anything that may travel a relayed path,
    /// directly or further down a stream's tree, has to fit in this.
    /// </summary>
    public const int MaxRelayablePayload = MaxUnreliablePayload - PeerNetwork.RelayWrapping - SessionCrypto.Overhead - 2;

    // Chat, relaying, files, voice and media use five; a peer asking for more is not playing by the rules.
    private const int MaxChannels = 16;

    private readonly object _gate = new();
    private readonly PeerIdentity _local;
    private readonly PeerId? _expected;
    private readonly Action<byte[], IPEndPoint> _send;
    private readonly PeerNetworkOptions _options;
    private readonly ECDiffieHellman _eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _ephPublic;
    private readonly byte[] _instance;
    private readonly Dictionary<byte, ReliableChannel> _channels = new();
    private readonly TaskCompletionSource<PeerConnection> _established = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Most dials are fired and forgotten; one that times out is normal (a stale address), not a failed task for anyone to report.
    private void ObserveEstablished() => _established.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private SessionCrypto? _crypto;
    private byte[]? _remoteEph;

    // A hello is a signed statement that "this temporary key is mine". It is not proof that the one sending it now holds the key: a
    // hello is public to everyone who ever connected to its author, and can be repeated by anyone. So a hello only makes a
    // candidate session, and the connection counts as made (or the session as replaced) once a frame arrives that is sealed with
    // that session's keys, which only the holder of the temporary key can make.
    private sealed class Candidate
    {
        public required SessionCrypto Crypto { get; init; }
        public required byte[] Eph { get; init; }
        public required byte[] SessionId { get; init; }
        public required byte[] PublicKey { get; init; }
        public required byte[] Instance { get; init; }
        public required PeerId Id { get; init; }
        public required PeerId Account { get; init; }
        public long At { get; set; }
        public required byte[] EcdhSecret { get; init; }
        /// <summary>We are the side that offers an ML-KEM key (the side whose temporary key sorts lower).</summary>
        public required bool Low { get; init; }
        /// <summary>Set once the other end, having proved it holds its key, turns out to do ML-KEM: this session counts only with the keys made with both.</summary>
        public KemUpgrade? Upgrade { get; set; }

        public void Dispose()
        {
            Crypto.Dispose();
            Upgrade?.Hybrid?.Dispose();
        }
    }

    // How far the ML-KEM exchange of a candidate has come.
    private sealed class KemUpgrade
    {
        public MLKemPrivateKeyParameters? Key;      // the offering side's
        public byte[]? PublicKey;                    // what is offered (ours, or theirs once both parts are here)
        public byte[]? Ciphertext;                   // the answer (ours to repeat, or theirs)
        public readonly byte[]?[] Parts = new byte[]?[2];
        public SessionCrypto? Hybrid;
        public byte[]? SessionId;
        public long LastSent;
    }

    private readonly List<Candidate> _candidates = new();
    private const int MaxCandidates = 4;

    /// <summary>How long a candidate is kept without hearing the hello again. A real peer keeps repeating its hello until it is answered.</summary>
    internal static readonly TimeSpan CandidateLifetime = TimeSpan.FromSeconds(8);

    /// <summary>The connection was started by a hello from someone else (not dialled by us).</summary>
    internal bool Inbound { get; set; }

    // A UDP proxy forgets a quiet caller, Traefik (as in Pangolin) after three seconds, and what follows then reaches us from a port we do not know.
    // So on a connection that came through one we ping this often and ask for an answer, which keeps both directions busy, whatever the other end's version.
    private const long ProxiedPingMs = 1000;

    /// <summary>This connection came to us through a proxy: keep it from going quiet.</summary>
    internal bool Proxied { get; set; }

    private long _lastProbed;

    /// <summary>
    /// A direct connection that has a spare path beside it is judged as a relayed one is (see <see cref="PeerNetworkOptions.ForRelayedPaths"/>):
    /// pinged often and given up on after a shorter silence, since there is somewhere to go. Null otherwise.
    /// </summary>
    internal PeerNetworkOptions? Watch { get; set; }

    /// <summary>A hello checked out but nothing has been confirmed yet.</summary>
    internal bool HasCandidate { get { lock (_gate) return _candidates.Count > 0; } }

    /// <summary>An inbound connection that has not proved anything yet. These are few and short-lived.</summary>
    internal bool IsProvisional { get { lock (_gate) return Inbound && State == ConnectionState.Connecting && _candidates.Count > 0; } }
    private long _startedAt, _lastHelloSent, _lastSent, _lastReceived, _lastPingReceived;

    internal PeerConnection(PeerIdentity local, IPEndPoint remote, PeerId? expected, Action<byte[], IPEndPoint> send, PeerNetworkOptions options, byte[] instance, PeerId? relayedVia = null)
    {
        RelayedVia = relayedVia;
        _instance = instance;
        _local = local;
        RemoteEndPoint = remote;
        _expected = expected;
        _send = send;
        _options = options;
        _ephPublic = _eph.ExportSubjectPublicKeyInfo();
        _startedAt = _lastReceived = Environment.TickCount64;
        ObserveEstablished();
    }

    public IPEndPoint RemoteEndPoint { get; }

    public PeerId? RelayedVia { get; }
    public bool IsRelayed => RelayedVia != null;
    internal PeerId? Expected => _expected;
    internal long LastReceivedAt => Volatile.Read(ref _lastReceived);

    /// <summary>How long ago this connection was started, in milliseconds.</summary>
    internal long Age => Environment.TickCount64 - _startedAt;

    /// <summary>
    /// True once two pings have arrived from the other end within four seconds of each other. A version that only pings when it has been quiet for
    /// ten seconds never does, so this says the other end pings often (see <see cref="SendPing"/>) and can be judged by a short silence.
    /// </summary>
    internal bool SendsFastPings { get; private set; }

    // Smoothed from how long confirmations of reliable data take (see ReliableChannel.OnAck); a tenth of the new figure each time, so one slow
    // one does not swing it. Null until something has been confirmed, and stale for a connection that has been idle since.
    private double _roundTripMs = double.NaN;

    private void NoteRoundTrip(double ms) =>
        Volatile.Write(ref _roundTripMs, double.IsNaN(_roundTripMs) ? ms : _roundTripMs * 0.9 + ms * 0.1);

    /// <summary>How long the other end takes to confirm what we send it, in milliseconds, or null when nothing has been confirmed yet.</summary>
    public double? RoundTripMs => Volatile.Read(ref _roundTripMs) is var v && !double.IsNaN(v) ? v : null;

    /// <summary>The fewest segments sent that <see cref="LossRate"/> is worked out from: with fewer, one resent segment would read as heavy loss.</summary>
    public const int MinSegmentsForLoss = 30;

    /// <summary>
    /// The share of the reliable segments we sent lately that had to be sent again (0 to 1), as an estimate of the packets lost on the way, or null
    /// when too little has been sent to say. A segment the other end was only slow to confirm counts too, so a line that is busy or slow reads as
    /// somewhat lossy; and it only covers what we send, not what we receive.
    /// </summary>
    public double? LossRate
    {
        get
        {
            long sent = 0, again = 0;
            lock (_gate)
                foreach (var ch in _channels.Values)
                {
                    var (s, a) = ch.Transmissions;
                    sent += s;
                    again += a;
                }
            return sent >= MinSegmentsForLoss ? (double)again / (sent + again) : null;
        }
    }

    /// <summary>Sends a ping now, so the other end hears from us even if there is nothing else to say.</summary>
    internal void SendPing()
    {
        lock (_gate)
        {
            if (State == ConnectionState.Established) SendFrameLocked(PingFrame());
        }
    }

    private byte[] PingFrame(bool probe = false) =>
        new[] { FramePing, (byte)((_options.PostQuantum ? PingCanMlKem : 0) | PingAnswers | (probe ? PingProbe : 0)) };

    /// <summary>
    /// Asks the other end to answer at once (after the network changed, to learn quickly whether this connection still gets through). An end that
    /// <see cref="AnswersProbes"/> sends a ping straight back; an older one is only heard from at its next keep-alive, up to ten seconds later.
    /// </summary>
    internal void Probe()
    {
        lock (_gate)
        {
            if (State == ConnectionState.Established) SendFrameLocked(PingFrame(probe: true));
        }
    }

    /// <summary>The other end has said in a ping that it answers <see cref="Probe"/> at once.</summary>
    internal bool AnswersProbes { get; private set; }

    /// <summary>The keys of the session in use were made with ML-KEM as well as ECDH.</summary>
    public bool IsPostQuantum { get; private set; }

    /// <summary>Random id of the remote app run. A different one from the same peer means it restarted.</summary>
    internal byte[]? RemoteInstance { get; private set; }
    public ConnectionState State { get; private set; } = ConnectionState.Connecting;
    public PeerId? RemoteId { get; private set; }
    public byte[]? RemotePublicKey { get; private set; }

    /// <summary>
    /// The person the remote device belongs to, proved by the certificate in its hello. The same as
    /// <see cref="RemoteId"/> for a device that has no certificate, including every device of an older version.
    /// </summary>
    public PeerId? RemoteAccount { get; private set; }

    public byte[]? SessionId { get; private set; }

    public string? CloseReason { get; private set; }

    public Task<PeerConnection> WhenEstablished => _established.Task;

    public event Action<PeerConnection>? Connected;
    public event Action<PeerConnection>? Closed;
    /// <summary>A session without ML-KEM was turned away: the device and the account at the other end, which have proved who they are.</summary>
    internal event Action<PeerId, PeerId>? Refused;
    public event DataReceivedHandler? DataReceived;

    public void SendReliable(byte channel, ReadOnlySpan<byte> message)
    {
        lock (_gate)
        {
            RequireEstablished();
            if (!_channels.TryGetValue(channel, out var ch)) _channels[channel] = ch = new ReliableChannel(WindowFor(channel));
            ch.Enqueue(message);
            PumpLocked(Environment.TickCount64);
        }
    }

    /// <summary>Bytes handed to <see cref="SendReliable"/> on a channel that the other end has not yet confirmed. A sender of something big waits for this to fall instead of piling it up.</summary>
    public long ReliableBacklog(byte channel)
    {
        lock (_gate) return _channels.TryGetValue(channel, out var ch) ? (long)ch.Pending * ReliableChannel.MaxSegment : 0;
    }

    // The channel that moves files gets a window four times the usual one on a direct path; through a relay (whose share per sender is small) it keeps the usual.
    private int WindowFor(byte channel) => channel == FileSwarmChannel && !IsRelayed ? 256 : 64;

    /// <summary>The channel number of the file swarm (<c>ChannelIds.FileSwarm</c>), which the transport gives a larger window.</summary>
    internal const byte FileSwarmChannel = 4;

    public void SendUnreliable(byte channel, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxUnreliablePayload) throw new ArgumentException("Payload too large for one datagram.", nameof(payload));
        lock (_gate)
        {
            RequireEstablished();
            var frame = new byte[2 + payload.Length];
            frame[0] = FrameUnreliable; frame[1] = channel;
            payload.CopyTo(frame.AsSpan(2));
            SendFrameLocked(frame);
        }
    }

    private void RequireEstablished()
    {
        if (State != ConnectionState.Established) throw new InvalidOperationException($"Connection is {State}.");
    }

    public void Close(bool notifyPeer = true) => CloseCore(notifyPeer, ClosedOnPurpose);

    private const string ClosedOnPurpose = "closed locally", ClosedByPeer = "was closed by the remote peer";

    /// <summary>The other end said it was closing the connection.</summary>
    internal bool ClosedByRemote => CloseReason == ClosedByPeer;

    /// <summary>
    /// The connection was ended rather than lost, so nothing should take over from it: by us (blocked, over a limit, shutting down), or by the other
    /// end over a direct path, which evidently works (quitting, or it has a connection it likes better).
    /// </summary>
    internal bool EndedOnPurpose => CloseReason == ClosedOnPurpose || (!IsRelayed && CloseReason == ClosedByPeer);

    /// <summary>Closes a connection whose path is gone (the member carrying it left): a spare path may take over.</summary>
    internal void CloseAsLost() => CloseCore(notifyPeer: false, "lost the member carrying it");

    private void CloseCore(bool notifyPeer, string reason)
    {
        lock (_gate)
        {
            if (State == ConnectionState.Closed) return;
            if (notifyPeer && State == ConnectionState.Established) SendFrameLocked(new[] { FrameClose });
            State = ConnectionState.Closed;
            CloseReason = reason;
            _crypto?.Dispose();
            _crypto = null;
            foreach (var candidate in _candidates) candidate.Dispose();
            _candidates.Clear();
        }
        _established.TrySetException(new IOException($"Connection to {RemoteEndPoint} {reason}."));
        Closed?.Invoke(this);
    }

    public void Dispose()
    {
        Close(notifyPeer: false);
        _eph.Dispose();
    }

    internal void Tick(long now)
    {
        string? timeout = null;
        lock (_gate)
        {
            for (int i = _candidates.Count - 1; i >= 0; i--)
                if (now - _candidates[i].At > CandidateLifetime.TotalMilliseconds) { _candidates[i].Dispose(); _candidates.RemoveAt(i); }
            // The offering side repeats what has not been answered (the other side only answers).
            foreach (var candidate in _candidates)
                if (candidate is { Low: true, Upgrade: { } upgrade } && now - upgrade.LastSent >= _options.HelloInterval.TotalMilliseconds)
                    SendUpgradeLocked(candidate, now);
            switch (State)
            {
                case ConnectionState.Connecting:
                    if (Inbound && _candidates.Count == 0) timeout = "did not prove it holds its key";
                    else if (now - _startedAt > _options.ConnectTimeout.TotalMilliseconds) timeout = "timed out while punching";
                    else if (now - _lastHelloSent >= _options.HelloInterval.TotalMilliseconds) SendHelloLocked(now);
                    break;
                case ConnectionState.Established:
                    var pace = Watch ?? _options;
                    if (now - _lastReceived > pace.IdleTimeout.TotalMilliseconds) { timeout = "went silent"; break; }
                    if (_channels.Values.Any(c => c.OldestUnackedAge(now) > _options.UnackedTimeout.TotalMilliseconds)) { timeout = "did not acknowledge our data"; break; }
                    foreach (var (id, ch) in _channels) if (ch.ConfirmationOwed) SendAckLocked(id, ch);
                    PumpLocked(now);
                    if (Proxied && now - _lastProbed >= ProxiedPingMs)
                    {
                        _lastProbed = now;
                        SendFrameLocked(PingFrame(probe: true));
                    }
                    else if (now - _lastSent >= pace.KeepAliveInterval.TotalMilliseconds) SendFrameLocked(PingFrame());
                    break;
            }
        }
        if (timeout != null) CloseCore(notifyPeer: false, timeout);
    }

    internal void OnDatagram(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 2 || packet[0] != Magic) return;

        var post = new List<Action>();
        lock (_gate)
        {
            if (State == ConnectionState.Closed) return;
            switch (packet[1])
            {
                case PacketHello: OnHelloLocked(packet, post); break;
                case PacketData: OnDataLocked(packet, post); break;
            }
        }
        foreach (var action in post) action();
    }

    private void OnHelloLocked(ReadOnlySpan<byte> packet, List<Action> post)
    {
        byte[] idKey, ephKey, sig, instance;
        byte[]? accountKey = null, certificate = null;
        try
        {
            int p = 2;
            if (packet[p++] != ProtocolVersion) return;
            idKey = ReadBlock(packet, ref p);
            ephKey = ReadBlock(packet, ref p);
            sig = ReadBlock(packet, ref p);
            instance = ReadBlock(packet, ref p);
            // A device linked to a person's account also says whose it is. Older versions never read past the instance.
            if (p < packet.Length)
            {
                accountKey = ReadBlock(packet, ref p);
                certificate = ReadBlock(packet, ref p);
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException) { return; }

        if (instance.Length != InstanceIdLength) return;
        if (!PeerIdentity.Verify(idKey, SignedHelloData(ephKey, instance), sig)) return;
        if (accountKey != null && !PeerIdentity.VerifyDevice(accountKey, idKey, certificate!)) return;

        var remoteId = PeerId.FromPublicKey(idKey);
        var remoteAccount = accountKey != null ? PeerId.FromPublicKey(accountKey) : remoteId;
        if (remoteId == _local.Id) { post.Add(() => CloseCore(false, "is ourselves")); return; }
        if (_expected is { } want && want != remoteId && want != remoteAccount) { post.Add(() => CloseCore(false, "presented an unexpected identity")); return; }
        if (State == ConnectionState.Established && RemoteId != remoteId) return;

        long now = Environment.TickCount64;

        // The temporary key of the session in use again: the other end repeating its hello until it hears from us. It says nothing
        // new, so it does not count as hearing from the other end (only a sealed frame does).
        if (State == ConnectionState.Established && _remoteEph != null && _remoteEph.AsSpan().SequenceEqual(ephKey))
        {
            if (now - _lastHelloSent >= 100)
            {
                SendHelloLocked(now);
                SendFrameLocked(PingFrame());   // it has not heard from us under these keys yet
            }
            return;
        }

        var candidate = _candidates.Find(c => c.Eph.AsSpan().SequenceEqual(ephKey));
        if (candidate == null)
        {
            var crypto = DeriveSession(ephKey, out var sessionId, out var secret, out bool low);
            candidate = new Candidate { Crypto = crypto, Eph = ephKey, SessionId = sessionId, EcdhSecret = secret, Low = low, PublicKey = idKey, Instance = instance, Id = remoteId, Account = remoteAccount, At = now };
            _candidates.Add(candidate);
            // Room is made from the oldest that has proved nothing: a replayed hello must not push out one that is part-way through its exchange.
            while (_candidates.Count > MaxCandidates) Drop(_candidates.Find(c => c.Upgrade == null) ?? _candidates[0]);
        }
        candidate.At = now;

        // Answer with a frame sealed with the candidate's keys. The real owner of the temporary key can open it, and its own answer is
        // what confirms the session on this side.
        SendFrameWith(candidate.Crypto, PingFrame());
        if (now - _lastHelloSent >= 100) SendHelloLocked(now);
    }

    // A frame opened with a candidate's ECDH keys, from an end that does ML-KEM too: it does not count yet. The exchange runs under these keys, and the
    // session counts once a frame sealed with the keys made from both secrets arrives.
    private void OnUpgradeFrameLocked(Candidate candidate, byte[] frame, long now)
    {
        candidate.At = now;
        bool first = candidate.Upgrade == null;
        var upgrade = candidate.Upgrade ??= new KemUpgrade();
        if (candidate.Low)
        {
            if (first)
            {
                upgrade.Key = MlKem.GenerateKey(out var publicKey);
                upgrade.PublicKey = publicKey;
                SendUpgradeLocked(candidate, now);
            }
            if (upgrade.Hybrid == null && frame[0] == FrameKemReply && TakePart(upgrade, frame, MlKem.CiphertextLength) is { } ciphertext)
            {
                upgrade.Ciphertext = ciphertext;
                MakeHybrid(candidate, MlKem.Decapsulate(upgrade.Key!, ciphertext));
                upgrade.Key = null;
                SendUpgradeLocked(candidate, now);
            }
            return;
        }

        // The offering side starts once it is heard from under these keys. The ping sent with our hello may have got there before the hello did, and been
        // dropped: answer the first frame, or nothing happens until a hello is repeated.
        if (first && frame[0] == FramePing) SendFrameWith(candidate.Crypto, PingFrame());
        if (frame[0] != FrameKemOffer) return;
        if (TakePart(upgrade, frame, MlKem.PublicKeyLength) is not { } offered) return;
        if (upgrade.Hybrid == null)
        {
            byte[] secret;
            try { (upgrade.Ciphertext, secret) = MlKem.Encapsulate(offered); }
            catch (ArgumentException) { Drop(candidate); return; }
            upgrade.PublicKey = offered;
            MakeHybrid(candidate, secret);
        }
        else if (!upgrade.PublicKey!.AsSpan().SequenceEqual(offered)) { Drop(candidate); return; }
        // A repeated offer gets the same answer again.
        SendPartsLocked(candidate.Crypto, FrameKemReply, upgrade.Ciphertext!);
    }

    private void Drop(Candidate candidate)
    {
        _candidates.Remove(candidate);
        candidate.Dispose();
    }

    // The part of a key or ciphertext in a frame; the whole of it once both parts have come.
    private static byte[]? TakePart(KemUpgrade upgrade, byte[] frame, int length)
    {
        if (frame.Length < 2 || frame[1] > 1) return null;
        int index = frame[1];
        if (frame.Length - 2 != (index == 0 ? KemPartLength : length - KemPartLength)) return null;
        upgrade.Parts[index] = frame[2..];
        if (upgrade.Parts[0] is not { } head || upgrade.Parts[1] is not { } tail) return null;
        upgrade.Parts[0] = upgrade.Parts[1] = null;   // a repeat is put together afresh
        return head.Concat(tail).ToArray();
    }

    // The offering side's next step: its key until it is answered, then a ping under the new keys until the other end is heard under them.
    private void SendUpgradeLocked(Candidate candidate, long now)
    {
        var upgrade = candidate.Upgrade!;
        upgrade.LastSent = now;
        if (upgrade.Hybrid is { } hybrid) SendFrameWith(hybrid, PingFrame());
        else SendPartsLocked(candidate.Crypto, FrameKemOffer, upgrade.PublicKey!);
    }

    private void SendPartsLocked(SessionCrypto crypto, byte type, byte[] data)
    {
        for (int index = 0; index < 2; index++)
        {
            var part = index == 0 ? data.AsSpan(0, KemPartLength) : data.AsSpan(KemPartLength);
            var frame = new byte[2 + part.Length];
            frame[0] = type; frame[1] = (byte)index;
            part.CopyTo(frame.AsSpan(2));
            SendFrameWith(crypto, frame);
        }
    }

    // The session's keys from both secrets, tied to everything that was exchanged. Its id is that transcript, so what proves itself against the
    // session id (a room membership) is tied to both exchanges too.
    private void MakeHybrid(Candidate candidate, byte[] kemSecret)
    {
        var upgrade = candidate.Upgrade!;
        var lowEph = candidate.Low ? _ephPublic : candidate.Eph;
        var highEph = candidate.Low ? candidate.Eph : _ephPublic;
        var transcript = SHA256.HashData(lowEph.Concat(highEph).Concat(upgrade.PublicKey!).Concat(upgrade.Ciphertext!).ToArray());
        var keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, candidate.EcdhSecret.Concat(kemSecret).ToArray(), 64, transcript, Encoding.ASCII.GetBytes("yaparr/v2/transport-hybrid"));
        upgrade.SessionId = transcript;
        upgrade.Hybrid = Keys(keys, candidate.Low);
    }

    private static SessionCrypto Keys(byte[] keys, bool low) =>
        low ? new SessionCrypto(keys[..32], keys[32..]) : new SessionCrypto(keys[32..], keys[..32]);

    // A frame opened with a candidate's keys proves the other end holds the temporary key it signed: that session replaces the one in
    // use (a restarted peer), or is the first.
    private bool PromoteLocked(Candidate candidate, List<Action> post, long now)
    {
        if (candidate.Upgrade?.Hybrid == null && _options.RequirePostQuantum)
        {
            // Said under the keys the other end can read, so that it does not go on believing it is connected.
            SendFrameWith(candidate.Crypto, new[] { FrameClose });
            PeerId device = candidate.Id, account = candidate.Account;
            Drop(candidate);
            bool unconnected = State == ConnectionState.Connecting;
            post.Add(() =>
            {
                Refused?.Invoke(device, account);
                // A session already in use, made with ML-KEM, is left alone.
                if (unconnected) CloseCore(notifyPeer: false, "is not post-quantum, which this device requires");
            });
            return false;
        }
        _crypto?.Dispose();
        var hybrid = candidate.Upgrade?.Hybrid;
        _crypto = hybrid ?? candidate.Crypto;
        if (hybrid != null) candidate.Crypto.Dispose();
        IsPostQuantum = hybrid != null;
        _candidates.Remove(candidate);
        foreach (var other in _candidates) other.Dispose();
        _candidates.Clear();
        _remoteEph = candidate.Eph;
        SessionId = hybrid != null ? candidate.Upgrade!.SessionId : candidate.SessionId;
        _channels.Clear();
        RemoteId = candidate.Id;
        RemoteAccount = candidate.Account;
        RemotePublicKey = candidate.PublicKey;
        RemoteInstance = candidate.Instance;
        State = ConnectionState.Established;
        _lastSent = _lastReceived = now;
        // The other end may not have heard from us yet: tell it, so it can confirm on its side without waiting for something to say.
        SendFrameLocked(PingFrame());
        post.Add(() => { _established.TrySetResult(this); Connected?.Invoke(this); });
        return true;
    }

    private void OnDataLocked(ReadOnlySpan<byte> packet, List<Action> post)
    {
        if (_crypto == null && _candidates.Count == 0) return;
        var frame = _crypto?.Decrypt(packet, headerLength: 2);
        Candidate? via = null;
        bool hybrid = false;
        if (frame == null)
            foreach (var candidate in _candidates)
            {
                if (candidate.Upgrade?.Hybrid is { } both && (frame = both.Decrypt(packet, headerLength: 2)) != null) { via = candidate; hybrid = true; break; }
                if ((frame = candidate.Crypto.Decrypt(packet, headerLength: 2)) != null) { via = candidate; break; }
            }
        if (frame == null || frame.Length == 0) return;

        long now = Environment.TickCount64;
        if (via != null)
        {
            // An end that does ML-KEM says so in its pings, and sends nothing else until the exchange is done. So data as the first thing under the
            // ECDH keys comes from an older version, and there is no going back to those keys once an end has said it can.
            bool canMlKem = _options.PostQuantum && (via.Upgrade != null || frame[0] is FrameKemOffer or FrameKemReply
                || (frame[0] == FramePing && frame.Length >= 2 && (frame[1] & PingCanMlKem) != 0));
            if (!hybrid && canMlKem) { OnUpgradeFrameLocked(via, frame, now); return; }
            if (!PromoteLocked(via, post, now)) return;
        }
        _lastReceived = now;

        switch (frame[0])
        {
            case FrameUnreliable when frame.Length >= 2:
            {
                byte ch = frame[1];
                var data = frame.AsMemory(2);
                post.Add(() => DataReceived?.Invoke(this, ch, data, false));
                break;
            }
            case FrameReliable when frame.Length >= 7:
            {
                byte ch = frame[1];
                uint seq = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(2));
                bool last = (frame[6] & 1) != 0;
                if (!_channels.TryGetValue(ch, out var channel))
                {
                    if (_channels.Count >= MaxChannels) { post.Add(() => CloseCore(notifyPeer: false, "used too many channels")); break; }
                    _channels[ch] = channel = new ReliableChannel(WindowFor(ch));
                }

                var delivered = new List<byte[]>();
                if (!channel.OnSegment(seq, last, frame[7..], delivered))
                {
                    post.Add(() => CloseCore(notifyPeer: false, "sent a message that is too large"));
                    break;
                }
                if (channel.ShouldConfirm) SendAckLocked(ch, channel);
                foreach (var msg in delivered) post.Add(() => DataReceived?.Invoke(this, ch, msg, true));
                break;
            }
            case FrameAck when frame.Length >= 6:
                if (_channels.TryGetValue(frame[1], out var acked))
                {
                    if (acked.OnAck(BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(2)), now, frame.AsSpan(6)) is { } sample) NoteRoundTrip(sample);
                    PumpLocked(now);
                }
                break;
            case FramePing:
                if (_lastPingReceived != 0 && now - _lastPingReceived <= 4000) SendsFastPings = true;
                _lastPingReceived = now;
                if (frame.Length >= 2 && (frame[1] & PingAnswers) != 0) AnswersProbes = true;
                // The answer is a plain ping (no probe flag), so two ends never keep asking each other.
                if (frame.Length >= 2 && (frame[1] & PingProbe) != 0 && State == ConnectionState.Established) SendFrameLocked(PingFrame());
                break;
            case FrameClose:
                post.Add(() => CloseCore(notifyPeer: false, ClosedByPeer));
                break;
        }
    }

    private void PumpLocked(long now)
    {
        foreach (var (id, ch) in _channels)
        {
            byte channelId = id;
            ch.Pump(now, (seq, last, payload) =>
            {
                var frame = new byte[7 + payload.Length];
                frame[0] = FrameReliable; frame[1] = channelId;
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), seq);
                frame[6] = (byte)(last ? 1 : 0);
                payload.CopyTo(frame.AsSpan(7));
                SendFrameLocked(frame);
            });
        }
    }

    // An older version reads the first six bytes and leaves the rest.
    private void SendAckLocked(byte id, ReliableChannel channel)
    {
        var beyond = channel.WriteBeyond();
        var frame = new byte[6 + beyond.Length];
        frame[0] = FrameAck; frame[1] = id;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), channel.Expected);
        beyond.CopyTo(frame.AsSpan(6));
        channel.Confirmed();
        SendFrameLocked(frame);
    }

    private void SendFrameLocked(byte[] frame)
    {
        if (_crypto == null) return;
        SendFrameWith(_crypto, frame);
        _lastSent = Environment.TickCount64;
    }

    private void SendFrameWith(SessionCrypto crypto, byte[] frame) => _send(crypto.Encrypt(new[] { Magic, PacketData }, frame), RemoteEndPoint);

    /// <summary>
    /// Sends this connection's hello to other addresses as well (guessed ports of a peer behind a strict router). Nothing is sent once the connection
    /// is made. The hello says who we are and holds no address, so the same one serves for every guess.
    /// </summary>
    internal bool SendHelloTo(IEnumerable<IPEndPoint> targets)
    {
        lock (_gate)
        {
            if (State != ConnectionState.Connecting) return false;
            var hello = HelloPacketLocked();
            foreach (var target in targets) _send(hello, target);
            return true;
        }
    }

    private void SendHelloLocked(long now)
    {
        _send(HelloPacketLocked(), RemoteEndPoint);
        _lastHelloSent = now;
    }

    private byte[] HelloPacketLocked()
    {
        var sig = _local.Sign(SignedHelloData(_ephPublic, _instance));
        using var ms = new MemoryStream();
        ms.WriteByte(Magic); ms.WriteByte(PacketHello); ms.WriteByte(ProtocolVersion);
        WriteBlock(ms, _local.PublicKey);
        WriteBlock(ms, _ephPublic);
        WriteBlock(ms, sig);
        WriteBlock(ms, _instance);
        if (_local.DeviceCertificate is { } certificate)
        {
            WriteBlock(ms, _local.AccountPublicKey);
            WriteBlock(ms, certificate);
        }
        return ms.ToArray();
    }

    private SessionCrypto DeriveSession(byte[] remoteEph, out byte[] sessionId, out byte[] secret, out bool low)
    {
        using var theirs = ECDiffieHellman.Create();
        theirs.ImportSubjectPublicKeyInfo(remoteEph, out _);
        secret = _eph.DeriveRawSecretAgreement(theirs.PublicKey);

        low = _ephPublic.AsSpan().SequenceCompareTo(remoteEph) < 0;
        var salt = SHA256.HashData(low ? _ephPublic.Concat(remoteEph).ToArray() : remoteEph.Concat(_ephPublic).ToArray());
        sessionId = salt;
        var keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 64, salt, Encoding.ASCII.GetBytes("yaparr/v1/transport"));
        return Keys(keys, low);
    }

    private static byte[] SignedHelloData(byte[] ephPublic, byte[] instance) => HelloContext.Concat(ephPublic).Concat(instance).ToArray();

    private static void WriteBlock(Stream s, byte[] data)
    {
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)data.Length);
        s.Write(len);
        s.Write(data);
    }

    private static byte[] ReadBlock(ReadOnlySpan<byte> packet, ref int pos)
    {
        int len = BinaryPrimitives.ReadUInt16BigEndian(packet[pos..]);
        pos += 2;
        var block = packet.Slice(pos, len).ToArray();
        pos += len;
        return block;
    }
}
