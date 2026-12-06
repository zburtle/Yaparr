using Yaparr.Identity;

namespace Yaparr.Chat;

public sealed partial class ChatNode
{
    /// <summary>
    /// How each person we are connected to is reached, with a diagnosis for each. <paramref name="loss"/> gives the share of packets lost
    /// for someone, when something measured it (voice does); there is no round-trip figure to give yet.
    /// </summary>
    public IReadOnlyList<(PeerHealth Health, HealthDiagnosis Diagnosis)> GetNetworkHealth(Func<PeerId, double?>? loss = null)
    {
        var own = GetOwnNetwork();
        return _peers.Values.OrderBy(p => p.Id.Value, StringComparer.Ordinal).Select(p =>
        {
            var health = new PeerHealth(p.Id, p.Name ?? p.Id.Short, GetLink(p.Id),
                p.Connection.RelayedVia, p.Connection.RelayedVia is { } via ? NameOf(via) : null, p.CanRelay, null, loss?.Invoke(p.Id));
            return (health, HealthDiagnoser.Diagnose(health, own));
        }).ToList();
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
