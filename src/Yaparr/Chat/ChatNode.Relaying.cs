using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

// Members with a good connection relay for the others in their rooms. Nobody opts in or out: whether you relay
// follows from what your network can do, so rooms get relays without anyone having to volunteer.
public sealed partial class ChatNode
{
    private int _announcedRelay = -1;
    private volatile bool _relayForOthers;

    /// <summary>
    /// Whether this node passes things on for others (<see cref="ChatNodeOptions.RelayForOthers"/>). Turning it off tells everyone, stops
    /// forwarding at once, and sends away those who get a stream through us so that they find another way.
    /// </summary>
    public bool RelayForOthers
    {
        get => _relayForOthers;
        set
        {
            if (_relayForOthers == value) return;
            _relayForOthers = value;
            if (!value) DropStreamChildren();
            AnnounceRelayCapability();
        }
    }

    /// <summary>For tests: pretend to have (or lack) the kind of connection that relays, whatever the network says.</summary>
    internal bool? RelayCapableOverride { get; set; }

    /// <summary>
    /// True when this node relays for other members: it has a public address, an open port mapping or a router that
    /// keeps the same public port for every destination, so two members who cannot reach each other can both reach it.
    /// </summary>
    public bool IsRelayCapable
    {
        get
        {
            if (!_options.EnableRelaying || !_relayForOthers) return false;
            if (RelayCapableOverride is { } forced) return forced;
            var status = NetworkStatus;
            return status.Mapping != null || status.Nat.Type is NatType.Open or NatType.EndpointIndependent;
        }
    }

    /// <summary>What this node has forwarded for other members, and what its limits turned away.</summary>
    public RelayStats RelayStats => Network.RelayStats;

    private long _madeDirect, _madeViaMember, _madeViaServer, _movedOffServer, _standbyTookOver;

    /// <summary>
    /// How the people we are connected to are reached right now, and how connections have ended up since this node started: how
    /// many were made straight, through a member and through the shared server, how many were moved off the server onto a member,
    /// and how many times a standby path took over from one that was lost. Shows how much load the members take off the server.
    /// </summary>
    public ConnectionPaths GetConnectionPaths()
    {
        int direct = 0, member = 0, server = 0, postQuantum = 0;
        foreach (var state in _peers.Values)
        {
            if (state.Connection.IsPostQuantum) postQuantum++;
            if (state.Connection.IsRelayed) member++;
            else if (IsOnSharedServer(state.Connection)) server++;
            else direct++;
        }
        return new ConnectionPaths(direct, member, server,
            Interlocked.Read(ref _madeDirect), Interlocked.Read(ref _madeViaMember), Interlocked.Read(ref _madeViaServer),
            Interlocked.Read(ref _movedOffServer), Interlocked.Read(ref _standbyTookOver))
            { PostQuantum = postQuantum, PortPunchesTried = PunchCounts.Tried, PortPunchesWorked = PunchCounts.Worked };
    }

    // Counts a connection that has just been made, and notes when it replaces one that ran through the shared server.
    internal void CountConnectionMade(PeerConnection conn, PeerConnection? replaced)
    {
        if (conn.IsRelayed)
        {
            Interlocked.Increment(ref _madeViaMember);
            if (replaced is { IsRelayed: false } && IsOnSharedServer(replaced)) Interlocked.Increment(ref _movedOffServer);
        }
        else if (IsOnSharedServer(conn)) Interlocked.Increment(ref _madeViaServer);
        else Interlocked.Increment(ref _madeDirect);
    }

    private bool MaySharedRoomRelay(PeerConnection a, PeerConnection b) =>
        IsRelayCapable && a.RemoteId is { } x && b.RemoteId is { } y && !IsBlocked(x) && !IsBlocked(y) &&
        _rooms.Values.Any(r => r.MemberStates.ContainsKey(x) && r.MemberStates.ContainsKey(y));

    // A shared screen or camera needs many times what is relayed for anyone. While someone shares one with a room, what we relay from them
    // to another member of it comes out of what we give to passing streams on (two fifths of the measured upload, as if we were watching
    // and forwarding it ourselves), so relaying never takes more of the connection than that. Only the sharer's own direction counts, and
    // only for as long as the share is announced; everything else keeps the small caps.
    private bool TakeRelayedStreamAllowance(PeerId from, PeerId to, int bytes) =>
        (IsSharingWith(from, to) || IsFriendRelayPair(from, to)) && MediaBudget.TryTake(bytes, Environment.TickCount64);

    internal bool IsSharingWith(PeerId sharer, PeerId viewer)
    {
        long now = Environment.TickCount64;
        return _rooms.Values.Any(r => r.MemberStates.ContainsKey(sharer) && r.MemberStates.ContainsKey(viewer)
            && r.Media.Values.Any(g => g.Info.Root == sharer && g.Info.Kind != "voice" && now - g.AnnSeenAt <= LifetimeMs(g)));
    }

    /// <summary>Tells everyone we are connected to whether we relay and whether our router is strict, when either has changed since last time.</summary>
    internal void AnnounceRelayCapability()
    {
        AnnounceFriendRelay(always: false);
        bool relay = IsRelayCapable, strict = HasStrictRouter;
        int now = (relay ? 1 : 0) | (strict ? 2 : 0);
        int before = Interlocked.Exchange(ref _announcedRelay, now);
        if (before == now) return;
        if (before == -1 || ((before ^ now) & 1) != 0)
            _options.Log?.Invoke(relay ? "your connection can relay for other members of your rooms" : "no longer relaying for other members");
        foreach (var peer in _peers.Values)
            Send(peer.Connection, new Wire { Type = Wire.Caps, Rly = relay, Sym = strict });
    }

    /// <summary>
    /// Our router gives a new public port for every destination (symmetric NAT) and nothing makes up for it (no port mapping, no VPN): others can reach
    /// us directly only by guessing the port our router picked for them. Told to the members we are connected to, who pass it on when they introduce us.
    /// </summary>
    internal bool HasStrictRouter
    {
        get
        {
            if (StrictRouterOverride is { } forced) return forced;
            // Given an address that others can dial, it does not matter what our own router does.
            if (PublicEndPoint != null) return false;
            var status = NetworkStatus;
            return status.Nat.Type == NatType.Symmetric && status.Mapping == null && _tunnel == null;
        }
    }

    /// <summary>Our router keeps one public port for every destination (or a port is mapped): what we send to a guessed port carries our usual address.</summary>
    private bool HasEasyRouter
    {
        get
        {
            var status = NetworkStatus;
            return status.Mapping != null || status.Nat.Type is NatType.Open or NatType.EndpointIndependent;
        }
    }

    /// <summary>
    /// A peer behind a strict router reaches us from a port we do not know: its router picks a new one for us, usually close to the one it used for
    /// the member that introduced it (many routers count up). When our own router is easy, our hellos also go to the ports around that one; the one
    /// that hits the port its router opened for us gets through, and opens ours for its answer. Two strict routers cannot meet this way (that is left
    /// to a relay). See <see cref="PeerNetwork.GuessPorts"/>.
    /// </summary>
    private void GuessPorts(PeerConnection conn, PeerId target)
    {
        if (!HasEasyRouter || conn.State != ConnectionState.Connecting || conn.IsRelayed) return;
        _options.Log?.Invoke($"{target.Short} is behind a strict router; guessing its port near {conn.RemoteEndPoint}");
        Network.GuessPorts(conn, target, _cts.Token);
    }

    /// <summary>
    /// The connected members who could carry traffic to this person: those that introduced them and are known to relay,
    /// then those that have not said (older versions). Members known not to relay are never asked.
    /// </summary>
    private List<PeerConnection> RelayCandidates(PeerId target)
    {
        var ids = new HashSet<PeerId>();
        if (_introducedVia.TryGetValue(target, out var vias)) ids.UnionWith(vias.Keys);
        // Also anyone who says they are connected to the target, so a path can move to another member when the first leaves.
        foreach (var p in _peers.Values)
            if (_rooms.Keys.Any(k => p.Links(k).ContainsKey(target.Value))) ids.Add(p.Id);
        return ids
            .Select(id => _peers.GetValueOrDefault(id))
            .Where(p => p is { CanRelay: not false } && p.Connection is { IsRelayed: false, State: ConnectionState.Established })
            .OrderBy(p => p!.CanRelay == true ? 0 : 1)
            .Select(p => p!.Connection)
            .ToList();
    }

    // Someone connecting to us through a member is accepted if that member introduced them, or says it is connected to them.
    // The handshake still proves who they are, so this only decides whether we answer at all.
    private bool MayAcceptRelayed(PeerConnection via, PeerId from) =>
        via.RemoteId is { } v && !IsBlocked(from) && !IsBlocked(v) &&
        (IsOurFriendRelay(v) || (_introducedVia.TryGetValue(from, out var vias) && vias.ContainsKey(v)) ||
         (_peers.TryGetValue(v, out var state) && _rooms.Keys.Any(k => state.Links(k).ContainsKey(from.Value))));

    private const long StandbyRetryMs = 10_000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PeerId, (long At, int Times)> _standbyTried = new();

    /// <summary>
    /// The most people we can be connected to and still keep a spare path beside direct connections. A member carries at most 24 pairs
    /// (<see cref="Transport.PeerNetworkOptions.MaxRelayedPairs"/>) and a spare takes one: six others are a group of seven, whose 21 pairs fit
    /// even if one member carried every spare.
    /// </summary>
    internal const int MaxPeopleForDirectStandbys = 6;

    // Only beside a connection that has lasted: while a group is still connecting up it can look small for a moment.
    private const long DirectStandbyAfterMs = 15_000;

    // Not on a device that is not relaying for others just now (a phone saving its battery or data), since a spare pings every few seconds.
    private bool KeepsDirectStandby(PeerId peer) =>
        _options.EnableRelaying && _relayForOthers && _peers.ContainsKey(peer) && _peers.Count <= MaxPeopleForDirectStandbys;

    /// <summary>
    /// Someone we reach through a member keeps a second path ready through another member; in a small group, someone we reach directly
    /// keeps one through a member too. If the path in use is lost, the spare takes over at once, with no new handshake and nothing for the
    /// person to notice.
    /// </summary>
    private void EnsureStandby(PeerState peer)
    {
        var conn = peer.Connection;
        if (!_options.EnableRelaying || conn.State != ConnectionState.Established) return;
        bool direct = !conn.IsRelayed;
        if (Network.HasStandby(peer.Id))
        {
            if (direct && !KeepsDirectStandby(peer.Id)) Network.DropDirectStandby(peer.Id);   // the group has grown, or we stopped relaying
            return;
        }
        // Beside a direct connection, only one of the two opens it, so that they do not each pick a different member.
        if (direct && (conn.Age < DirectStandbyAfterMs || string.CompareOrdinal(Id.Value, peer.Id.Value) > 0 || IsOnSharedServer(conn) || !KeepsDirectStandby(peer.Id))) return;
        long now = Environment.TickCount64;
        int times = 0;
        if (_standbyTried.TryGetValue(peer.Id, out var last))
        {
            // Someone on a version that keeps no spare beside a direct connection never answers: ask them less and less often.
            long wait = direct ? StandbyRetryMs << Math.Min(last.Times * 2, 6) : StandbyRetryMs;
            if (now - last.At < wait) return;
            times = last.Times;
        }
        var relay = RelayCandidates(peer.Id).FirstOrDefault(c => c.RemoteId != conn.RelayedVia && c.RemoteId != peer.Id);
        if (relay == null) return;
        _standbyTried[peer.Id] = (now, times + 1);
        _options.Log?.Invoke($"keeping a standby path to {peer.Id.Short} via {relay.RemoteId!.Value.Short}");
        Network.ConnectStandby(relay, peer.Id);
    }

    private void OnStandbyReady(PeerConnection standby)
    {
        if (standby.RemoteId is not { } id || !_peers.TryGetValue(id, out var state)) return;
        state.KnowSession(standby.SessionId);
        _standbyTried.TryRemove(id, out _);
    }

    // The path in use was lost and the standby took over. Same person, same state: only the connection under it changed.
    private void OnConnectionPromoted(PeerConnection lost, PeerConnection now)
    {
        if (now.RemoteId is not { } id || !_peers.TryGetValue(id, out var state)) return;
        state.KnowSession(lost.SessionId);
        state.KnowSession(now.SessionId);
        state.Connection = now;
        Interlocked.Increment(ref _standbyTookOver);
        _options.Log?.Invoke($"{id.Short}: path via {lost.RelayedVia?.Short ?? "direct"} lost; continuing via {now.RelayedVia?.Short} (standby)");
        if (!lost.IsRelayed) _ = ReturnToDirectAsync(id, lost.RemoteEndPoint);
        // Anything sent on the lost path and not yet confirmed goes again on the new one.
        ResendTo(state, o => o.DirectPeer == id, o => o.DirectWire!);
        foreach (var room in _rooms.Values)
            if (room.MemberStates.ContainsKey(id))
                ResendTo(state, o => o.Room == room, o => new Wire { Type = Wire.Message, Room = RefTo(room, state), Msgs = new[] { o.Signed! } });
    }

    // A member carries less than a direct path does, so after a direct one is lost it is tried again for a while.
    private async Task ReturnToDirectAsync(PeerId id, System.Net.IPEndPoint endPoint)
    {
        try
        {
            foreach (int seconds in new[] { 2, 60, 300, 900 })
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), _cts.Token).ConfigureAwait(false);
                if (!_peers.TryGetValue(id, out var state) || !state.Connection.IsRelayed) return;
                Network.ForgetOwner(endPoint);
                Network.Connect(endPoint, id);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>True while we should keep trying a path through another member: nothing works yet, or only the shared TURN server does.</summary>
    private bool WantsPeerRelay(PeerId target) =>
        !_peers.TryGetValue(target, out var state) || (!state.Connection.IsRelayed && IsOnSharedServer(state.Connection));

    // Whose address records named which addresses.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<System.Net.IPEndPoint, PeerId> _listedBy = new();
    private const int MaxListed = 1000;

    internal void NoteListed(PeerId owner, IEnumerable<System.Net.IPEndPoint> addresses)
    {
        if (_listedBy.Count >= MaxListed) _listedBy.Clear();
        foreach (var address in addresses) _listedBy[address] = owner;
    }

    /// <summary>For tests: say which addresses belong to the shared server.</summary>
    internal Func<System.Net.IPEndPoint, bool>? SharedServerAddressOverride { get; set; }

    /// <summary>
    /// True for an address on the shared TURN server (where people's relay addresses are) when we are already
    /// connected to whoever it belongs to, however that connection runs. Dialling it again would only make the
    /// server carry a second path, or tear down the one through another member.
    /// </summary>
    internal bool IsRedundantServerPath(System.Net.IPEndPoint endPoint, PeerId? id)
    {
        bool onServer = SharedServerAddressOverride?.Invoke(endPoint)
            ?? (_turn?.ServerEndPoint is { } server && server.Address.Equals(endPoint.Address));
        if (!onServer) return false;
        // An address we have never reached ourselves may be in someone's address record.
        var who = id ?? Network.OwnerOf(endPoint) ?? (_listedBy.TryGetValue(endPoint, out var listed) ? listed : null);
        return who is { } w && _peers.ContainsKey(w);
    }

    /// <summary>For tests: say which connections run through the shared server.</summary>
    internal Func<PeerConnection, bool>? OnSharedServerOverride { get; set; }

    private bool IsOnSharedServer(PeerConnection conn) =>
        OnSharedServerOverride?.Invoke(conn) ?? (_turn is { } turn && !conn.IsRelayed && turn.UsesRelayFor(conn.RemoteEndPoint));
}
