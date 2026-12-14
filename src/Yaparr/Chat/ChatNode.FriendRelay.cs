using System.Collections.Concurrent;
using System.Net;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

// Friends, and your own devices, relay for each other (see docs/relaying.md). Someone behind a strict router cannot be reached by a stranger, but a friend of theirs with
// an open address can: the friend says where it can be dialled, the one behind the router stays connected to it and lists it in their address
// record, and anyone who cannot reach them goes through it. The connection still runs end to end; the friend passes on what it cannot read.
public sealed partial class ChatNode
{
    private volatile HashSet<string> _friends = new(StringComparer.Ordinal);
    private volatile bool _relayForFriends = true;
    private string _announcedFriendRelay = "";

    // Friends we are connected to who have said they will relay for us, and where a stranger can dial them.
    private readonly ConcurrentDictionary<PeerId, IPEndPoint> _friendOffers = new();
    private readonly ConcurrentDictionary<PeerId, (long Next, int Tries)> _friendDials = new();
    private readonly ConcurrentDictionary<PeerId, long> _listedRelayTried = new();

    private const int MaxListedRelays = 2, MaxFriendConnections = 32, FriendDialsPerRound = 4;
    private const long ListedRelayRetryMs = 15_000, MaxFriendDialWaitMs = 10 * 60_000;

    /// <summary>For tests: the people who count against the connection limit.</summary>
    internal int PeopleConnected => People(_peers.Values);

    /// <summary>For tests: say whether our router is strict.</summary>
    internal bool? StrictRouterOverride { get; set; }

    /// <summary>For tests: the address at which a stranger can dial us, when the network has not been looked at.</summary>
    internal IPEndPoint? ReachableEndPointOverride { get; set; }

    private IPEndPoint? _publicEndPoint;

    /// <summary>
    /// An address that forwards UDP to this node, such as a reverse proxy's (docs/headless.md). It is where others are told to reach us: in our
    /// address record and, for friend relaying, to friends. The node cannot find such an address by itself. Everyone who comes through the proxy
    /// arrives from the proxy's own address, so while this is set the limits on new connections from one local address are the limits for all of them.
    /// </summary>
    public IPEndPoint? PublicEndPoint
    {
        get => _publicEndPoint;
        set
        {
            if (Equals(_publicEndPoint, value)) return;
            _publicEndPoint = value;
            Network.SharesProxyAddress = value != null || _forwarding?.Mapping != null;
            if (value != null) _peerCache.RememberSelf(value);
            AnnounceRelayCapability();
            if (_started) _ = PublishRecordAsync();
        }
    }

    /// <summary>
    /// The people (account ids) who are friends. Friends carry each other's connections: see <see cref="RelayForFriends"/>. The app says who they
    /// are, and says it again whenever that changes.
    /// </summary>
    public void SetFriends(IEnumerable<PeerId> accounts)
    {
        var next = new HashSet<string>(accounts.Select(a => a.Value), StringComparer.Ordinal);
        if (next.SetEquals(_friends)) return;
        _friends = next;
        foreach (var id in _friendOffers.Keys)
            if (!IsFriendDevice(id)) _friendOffers.TryRemove(id, out _);
        AnnounceFriendRelay(always: true);
        if (_started) _ = PublishRecordAsync();
    }

    /// <summary>
    /// Whether this node relays for its friends and your other devices, including to people it shares no room with. It only can when a stranger can dial it (a public
    /// address or a mapped port). Turning it off stops forwarding for them at once.
    /// </summary>
    public bool RelayForFriends
    {
        get => _relayForFriends;
        set
        {
            if (_relayForFriends == value) return;
            _relayForFriends = value;
            AnnounceFriendRelay(always: false);
        }
    }

    private bool IsFriendDevice(PeerId device) =>
        _peers.TryGetValue(device, out var state) && IsFriend(state);

    // A friend we are connected to only as a friend: kept on top of the connection limit, so that friends do not crowd the members of rooms out.
    private bool IsFriendOnTheSide(PeerState state) => IsFriend(state) && !_rooms.Values.Any(r => r.MemberStates.ContainsKey(state.Id));

    // Another of your own devices counts as a friend here: an always-on one with an open address is the best relay you have.
    private bool IsFriend(PeerState state) => IsSibling(state) || _friends.Contains(state.AccountId.Value) || _friends.Contains(state.Id.Value);

    // Where someone we know nothing about can dial us: only a public address or a mapped port will answer a first packet from anywhere.
    private IPEndPoint? ReachableEndPoint
    {
        get
        {
            if (ReachableEndPointOverride is { } forced) return forced;
            if (PublicEndPoint is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork } given) return given;
            var status = NetworkStatus;
            var endPoint = status.Mapping?.ExternalEndPoint ?? (status.Nat.Type == NatType.Open ? status.Nat.PublicEndPoint : null);
            return endPoint?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? endPoint : null;
        }
    }

    // What we offer a friend: where to send strangers, or nothing.
    private IPEndPoint? FriendRelayOffer => _options.EnableRelaying && _relayForFriends ? ReachableEndPoint : null;

    // Told to friends only. An empty text takes an offer back.
    private void AnnounceFriendRelay(bool always)
    {
        string offer = FriendRelayOffer?.ToString() ?? "";
        if (!always && offer == _announcedFriendRelay) return;
        _announcedFriendRelay = offer;
        foreach (var peer in _peers.Values)
            if (IsFriend(peer)) Send(peer.Connection, new Wire { Type = Wire.Caps, Fr = offer });
    }

    private void OnFriendRelayOffer(PeerState peer, string offer)
    {
        if (!IsFriend(peer) || peer.Connection.IsRelayed) return;
        bool changed;
        if (IPEndPoint.TryParse(offer, out var endPoint) && endPoint.Port != 0 && endPoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            changed = !_friendOffers.TryGetValue(peer.Id, out var before) || !before.Equals(endPoint);
            _friendOffers[peer.Id] = endPoint;
        }
        else changed = _friendOffers.TryRemove(peer.Id, out _);
        if (changed && _started) _ = PublishRecordAsync();
    }

    private void ForgetFriendOffer(PeerId device)
    {
        if (_friendOffers.TryRemove(device, out _) && _started) _ = PublishRecordAsync();
    }

    // The friends we list in our address record: only when others cannot reach us directly.
    private List<FriendRelayAddress> ListedFriendRelays() =>
        !_options.EnableRelaying || !HasStrictRouter
            ? new()
            : _friendOffers.Where(o => Network.Get(o.Key) is { IsRelayed: false, State: ConnectionState.Established } && IsFriendDevice(o.Key))
                // Your own devices first: nothing about your friends is listed when one of them will do.
                .OrderBy(o => _peers.TryGetValue(o.Key, out var state) && IsSibling(state) ? 0 : 1)
                .ThenBy(o => o.Key.Value, StringComparer.Ordinal).Take(MaxListedRelays).Select(o => new FriendRelayAddress(o.Key, o.Value)).ToList();

    // Who we have lately passed things on for, to or from a friend: they are not dropped to make room while that goes on.
    private readonly ConcurrentDictionary<PeerId, long> _passedOn = new();
    private const long PassedOnMs = 60_000;

    private bool RelaysForAFriend => FriendRelayOffer != null && _peers.Values.Any(IsFriend);

    private bool UsesUsForAFriend(PeerId device) => _passedOn.TryGetValue(device, out var at) && Environment.TickCount64 - at < PassedOnMs;

    private bool MayFriendRelay(PeerConnection a, PeerConnection b)
    {
        if (FriendRelayOffer == null || a.RemoteId is not { } x || b.RemoteId is not { } y || IsBlocked(x) || IsBlocked(y) || !(IsFriendDevice(x) || IsFriendDevice(y)))
            return false;
        _passedOn[x] = _passedOn[y] = Environment.TickCount64;
        return true;
    }

    // What a friend's connection to someone outside our rooms takes, from them or to them.
    private bool IsFriendRelayPair(PeerId from, PeerId to) =>
        FriendRelayOffer != null && (IsFriendDevice(from) || IsFriendDevice(to))
        && !_rooms.Values.Any(r => r.MemberStates.ContainsKey(from) && r.MemberStates.ContainsKey(to));

    // A friend whose offer we took says it is who a stranger comes through; the handshake still proves who the stranger is.
    private bool IsOurFriendRelay(PeerId via) => _friendOffers.ContainsKey(via);

    // Friends stay connected, rooms or no rooms: it is what lets one behind a strict router be told who will relay for them.
    private async Task FriendRelayLoopAsync()
    {
        using var timer = new PeriodicTimer(_options.DiscoveryInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                AnnounceFriendRelay(always: false);     // the network may have been looked at again
                if (!_options.EnableRelaying) continue;
                long now = Environment.TickCount64;
                int dials = 0, connected = _peers.Values.Count(IsFriend);
                foreach (var account in _friends)
                {
                    if (dials >= FriendDialsPerRound || connected + dials >= MaxFriendConnections) break;
                    if (!IsValidPeerId(account)) continue;
                    var friend = new PeerId(account);
                    if (friend == AccountId || friend == Id || IsBlocked(friend)) continue;
                    if (HasDevicesOf(friend)) { _friendDials.TryRemove(friend, out _); continue; }
                    var dial = _friendDials.GetValueOrDefault(friend);
                    if (now < dial.Next) continue;
                    long wait = Math.Min((long)_options.DiscoveryInterval.TotalMilliseconds << Math.Min(dial.Tries + 3, 16), MaxFriendDialWaitMs);
                    _friendDials[friend] = (now + wait, dial.Tries + 1);
                    _pinned[friend.Value] = 0;
                    dials++;
                    _ = Task.Run(() => DialFriendAsync(friend));
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task DialFriendAsync(PeerId friend)
    {
        try
        {
            var recorded = await LookupRecordCachedAsync(friend, _cts.Token).ConfigureAwait(false);
            var found = await Discovery.FindPeersAsync(Topics.ForPeer(friend), _cts.Token).ConfigureAwait(false);
            foreach (var endPoint in recorded.Concat(found.Where(IsSomeoneElse).OrderBy(_ => Random.Shared.Next()).Take(MaxDirectDials)).Distinct())
                Network.Connect(endPoint, friend);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _options.Log?.Invoke($"could not look for {friend.Short}: {ex.Message}"); }
    }

    /// <summary>
    /// Someone we cannot reach, or only through the shared server, may have listed a friend of theirs to go through. Connects to that friend and then to
    /// them; true when it worked.
    /// </summary>
    internal async Task<bool> TryListedRelayAsync(PeerId target, CancellationToken ct)
    {
        if (!_options.EnableRelaying || IsBlocked(target)) return false;
        long now = Environment.TickCount64;
        if (_listedRelayTried.TryGetValue(target, out var last) && now - last < ListedRelayRetryMs) return false;
        _listedRelayTried[target] = now;
        try
        {
            foreach (var records in _discoveries.OfType<IPeerRecords>())
            {
                foreach (var listed in await records.LookupRelaysAsync(target, ct).ConfigureAwait(false))
                {
                    var (device, relay, endPoint) = listed;
                    if (device == Id || relay == Id || relay == device || IsBlocked(device) || IsBlocked(relay)) continue;
                    if (Network.Get(device) is { State: ConnectionState.Established } already && (already.IsRelayed || !IsOnSharedServer(already))) return true;

                    if (Network.Get(relay) is not { IsRelayed: false, State: ConnectionState.Established })
                    {
                        _pinned[relay.Value] = 0;
                        var dial = Network.Connect(endPoint, relay);
                        await Task.WhenAny(dial.WhenEstablished, Task.Delay(_options.Network.ConnectTimeout, ct)).ConfigureAwait(false);
                    }
                    if (Network.Get(relay) is not { IsRelayed: false, State: ConnectionState.Established } via) continue;

                    _options.Log?.Invoke($"no direct path to {device.Short}; going through their friend {relay.Short}");
                    var conn = Network.ConnectVia(via, device);
                    await Task.WhenAny(conn.WhenEstablished, Task.Delay(_options.Network.ConnectTimeout, ct)).ConfigureAwait(false);
                    if (Network.Get(device) is { IsRelayed: true, State: ConnectionState.Established }) return true;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _options.Log?.Invoke($"going through a friend of {target.Short} failed: {ex.Message}"); }
        return false;
    }
}
