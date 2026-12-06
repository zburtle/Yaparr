using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

public sealed partial class ChatNode
{
    /// <summary>
    /// How each person we are connected to is reached, with a diagnosis for each. <paramref name="loss"/> gives the share of packets lost
    /// for someone, when something measured it (voice does); without one the share of reliable segments the connection had to send again is used.
    /// </summary>
    public IReadOnlyList<(PeerHealth Health, HealthDiagnosis Diagnosis)> GetNetworkHealth(Func<PeerId, double?>? loss = null)
    {
        var own = GetOwnNetwork();
        var list = new List<PeerHealth>();
        foreach (var p in _peers.Values.OrderBy(p => p.Id.Value, StringComparer.Ordinal))
            list.Add(new PeerHealth(p.Id, p.Name ?? p.Id.Short, GetLink(p.Id),
                p.Connection.RelayedVia, p.Connection.RelayedVia is { } via ? NameOf(via) : null, p.CanRelay, p.Connection.RoundTripMs, loss?.Invoke(p.Id) ?? p.Connection.LossRate,
                RelayOptionsFor(p.Id)));
        // People our rooms know of that we are not connected to: the ones a member could carry a connection to.
        foreach (var (id, name) in UnconnectedMembers().OrderBy(m => m.Id.Value, StringComparer.Ordinal))
            list.Add(new PeerHealth(id, name, GetLink(id), RelayOptions: RelayOptionsFor(id)));
        return list.Select(h => (h, HealthDiagnoser.Diagnose(h, own))).ToList();
    }

    // Members of our rooms that we have no connection to, as far as the members we are connected to say (and the rooms' own lists).
    private List<(PeerId Id, string Name)> UnconnectedMembers()
    {
        var found = new Dictionary<PeerId, string>();
        foreach (var room in _rooms.Values)
        {
            foreach (var peer in _peers.Values)
                foreach (var (value, name) in peer.Links(room.RoomId))
                    if (IsValidPeerId(value)) found.TryAdd(new PeerId(value), name);
            foreach (var info in room.Indirect.Values) found.TryAdd(info.Id, info.DisplayName);
        }
        return found.Where(kv => kv.Key != Id && !_peers.ContainsKey(kv.Key) && !IsBlocked(kv.Key)).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    // The connected members that could carry traffic to this person right now. None when relaying is off or the person is reached well already.
    private IReadOnlyList<RelayOption> RelayOptionsFor(PeerId target)
    {
        if (!_options.EnableRelaying || IsBlocked(target) || !WantsPeerRelay(target)) return Array.Empty<RelayOption>();
        return RelayCandidates(target).Where(c => c.RemoteId is { } r && r != target).Select(c => new RelayOption(c.RemoteId!.Value, NameOf(c.RemoteId!.Value))).ToList();
    }

    /// <summary>
    /// Tries a connection to this person through a member at once, without waiting <see cref="ChatNodeOptions.RelayFallbackDelay"/> for the usual
    /// attempt (the one the "Ask a member to relay" button makes). <paramref name="via"/> names the member to ask; without one the best candidate is used.
    /// The member decides whether it will carry it: it refuses when its own network cannot relay, and its limits (see <c>docs/relaying.md</c>) still apply.
    /// </summary>
    public async Task<RelayRequestResult> RequestRelayAsync(PeerId target, PeerId? via = null, CancellationToken ct = default)
    {
        if (!_options.EnableRelaying) return RelayRequestResult.RelayingOff;
        if (IsBlocked(target) || target == Id) return RelayRequestResult.NotPossible;
        if (!WantsPeerRelay(target)) return RelayRequestResult.NotNeeded;
        var candidates = RelayCandidates(target).Where(c => c.RemoteId is { } r && r != target).ToList();
        if (via is { } wanted) candidates = candidates.Where(c => c.RemoteId == wanted).ToList();
        if (candidates.Count == 0) return RelayRequestResult.NoMemberCanRelay;
        var relay = candidates[0];
        _options.Log?.Invoke($"asked to relay to {target.Short} via {relay.RemoteId!.Value.Short}");
        var conn = Network.ConnectVia(relay, target);
        await Task.WhenAny(conn.WhenEstablished, Task.Delay(_options.Network.ConnectTimeout, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return conn.State == ConnectionState.Established ? RelayRequestResult.Connected : RelayRequestResult.NoAnswer;
    }

    /// <summary>What the diagnosis needs to know about this device's network.</summary>
    public OwnNetwork GetOwnNetwork()
    {
        var status = NetworkStatus;
        var turn = _turnOptions;
        return new OwnNetwork(status.Nat.Type, IsRelayCapable, turn is { Server.Length: > 0 }, turn is { Enabled: true }, status.Relay != null, VpnState == Yaparr.Vpn.VpnState.Connected);
    }

    private string NameOf(PeerId id) => _peers.TryGetValue(id, out var p) ? p.Name ?? id.Short : id.Short;

    /// <summary>
    /// Who in a room is connected to whom: this device to each member it is connected to, and the connections each of them reports. Null when
    /// the room is not one we are in. A member only reports its own connections, so a link between two others shows up once they have both said so.
    /// </summary>
    public RoomGraph? GetRoomGraph(string roomKey)
    {
        if (!_rooms.TryGetValue(roomKey, out var room)) return null;
        var nodes = new Dictionary<PeerId, GraphNode> { [Id] = new(Id, "You", true) };
        var edges = new HashSet<(PeerId, PeerId)>();
        void Edge(PeerId a, PeerId b) { if (a != b) edges.Add(string.CompareOrdinal(a.Value, b.Value) < 0 ? (a, b) : (b, a)); }
        foreach (var id in room.MemberStates.Keys)
        {
            if (!_peers.TryGetValue(id, out var state)) continue;
            nodes[id] = new GraphNode(id, state.Name ?? id.Short, false);
            Edge(Id, id);
            foreach (var (value, name) in state.Links(roomKey))
            {
                var other = new PeerId(value);
                if (!nodes.ContainsKey(other)) nodes[other] = new GraphNode(other, name, false);
                Edge(id, other);
            }
        }
        return new RoomGraph(room.Name ?? roomKey, nodes.Values.ToList(), edges.Select(e => new GraphEdge(e.Item1, e.Item2)).ToList());
    }
}

/// <summary>How <see cref="ChatNode.RequestRelayAsync"/> ended.</summary>
public enum RelayRequestResult
{
    /// <summary>A path through the member is up.</summary>
    Connected,
    /// <summary>The member did not answer in time (its own network may not allow relaying, or its limits are full). Yaparr keeps trying in the background.</summary>
    NoAnswer,
    /// <summary>Already reached directly or through a member: nothing to do.</summary>
    NotNeeded,
    /// <summary>No connected member is known to be connected to them and willing to relay.</summary>
    NoMemberCanRelay,
    /// <summary>Relaying is turned off on this device.</summary>
    RelayingOff,
    /// <summary>The person is blocked, or is this device.</summary>
    NotPossible,
}

public static class RelayRequestText
{
    /// <summary>What to tell the person once a request for a relay through <paramref name="member"/> has ended.</summary>
    public static string Describe(RelayRequestResult result, string member) => result switch
    {
        RelayRequestResult.Connected => $"Connected through {member}.",
        RelayRequestResult.NoAnswer => $"{member} did not answer in time. Yaparr keeps trying in the background.",
        RelayRequestResult.NotNeeded => "Already connected.",
        RelayRequestResult.NoMemberCanRelay => "No connected member can reach them.",
        RelayRequestResult.RelayingOff => "Relaying is turned off in this app.",
        _ => "That is not possible.",
    };
}
