using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

/// <summary>What could be done about a connection that is poor or missing. The app turns each into a button or a hint.</summary>
public enum HealthFix
{
    None,
    /// <summary>No TURN server is set up: setting one up (or importing a shared one) gives strict routers a path.</summary>
    SetUpTurn,
    /// <summary>A TURN server is set up but off.</summary>
    EnableTurn,
    /// <summary>A member that is connected to them can carry the connection: <c>ChatNode.RequestRelayAsync</c> tries it at once, without the usual wait.</summary>
    RelayViaMember,
    /// <summary>Wait: Yaparr is already trying again, or looking for a member to carry the connection.</summary>
    Wait,
    /// <summary>Ask the person (or a member with an open connection) to check their network.</summary>
    CheckTheirNetwork,
}

/// <summary>A plain-language reading of one connection: how bad it is, what to tell the person and what could be done.</summary>
public sealed record HealthDiagnosis(CheckLevel Level, string Text, HealthFix Fix = HealthFix.None);

/// <summary>
/// How one person is reached right now. <see cref="RttMs"/> and <see cref="LossRate"/> are null when nothing measured them: loss is only
/// known for someone heard in a call (see <c>VoiceSession.Quality</c>) and there is no round-trip figure for a connection yet.
/// </summary>
public sealed record PeerHealth(PeerId Id, string Name, PeerLink Link, PeerId? Via = null, string? ViaName = null,
    bool? RelaysForOthers = null, double? RttMs = null, double? LossRate = null, IReadOnlyList<RelayOption>? RelayOptions = null);

/// <summary>A connected member that could carry the connection to someone (see <c>ChatNode.RequestRelayAsync</c>).</summary>
public sealed record RelayOption(PeerId Id, string Name);

/// <summary>What the diagnosis needs to know about this device's own network.</summary>
public sealed record OwnNetwork(NatType Nat, bool CanRelay, bool TurnSetUp, bool TurnEnabled, bool TurnWorking, bool VpnUp = false)
{
    public bool Strict => Nat == NatType.Symmetric && !VpnUp && !CanRelay;
}

/// <summary>One person in the room view, and who they are connected to.</summary>
public sealed record GraphNode(PeerId Id, string Name, bool IsSelf);

/// <summary>A connection between two members, as far as this device has been told (its own, and those its peers report).</summary>
public sealed record GraphEdge(PeerId A, PeerId B);

/// <summary>Who in a room is connected to whom. <see cref="Groups"/> has more than one entry when the room is split.</summary>
public sealed record RoomGraph(string Room, IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges)
{
    /// <summary>The members grouped by who can reach whom (connected components), the group with this device first, then the largest.</summary>
    public IReadOnlyList<IReadOnlyList<GraphNode>> Groups
    {
        get
        {
            var parent = Nodes.ToDictionary(n => n.Id, n => n.Id);
            PeerId Find(PeerId x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            foreach (var e in Edges)
                if (parent.ContainsKey(e.A) && parent.ContainsKey(e.B)) parent[Find(e.A)] = Find(e.B);
            return Nodes.GroupBy(n => Find(n.Id))
                .Select(g => (IReadOnlyList<GraphNode>)g.ToList())
                .OrderByDescending(g => g.Any(n => n.IsSelf)).ThenByDescending(g => g.Count)
                .ToList();
        }
    }

    public bool IsSplit => Groups.Count > 1;

    /// <summary>One sentence for an owner: whether the room is whole and, if not, who is cut off.</summary>
    public string Describe()
    {
        var groups = Groups;
        if (groups.Count <= 1) return Nodes.Count <= 1 ? "Nobody else is here." : "Everyone in the room can reach everyone else.";
        var others = groups.Skip(1).Select(g => string.Join(", ", g.Select(n => n.Name)));
        return $"The room is split into {groups.Count} groups that cannot reach each other. You are with {string.Join(", ", groups[0].Where(n => !n.IsSelf).Select(n => n.Name).DefaultIfEmpty("nobody"))}; "
               + $"apart from you: {string.Join(" | ", others)}.";
    }
}

/// <summary>Turns what is known about a connection into a sentence a person can act on.</summary>
public static class HealthDiagnoser
{
    /// <summary>Above this share of packets made up, voice is audibly damaged.</summary>
    public const double BadLoss = 0.05;
    /// <summary>Above this round trip a conversation starts to feel delayed.</summary>
    public const double SlowRttMs = 300;

    public static HealthDiagnosis Diagnose(PeerHealth peer, OwnNetwork own)
    {
        string name = peer.Name;
        switch (peer.Link)
        {
            case PeerLink.Offline when peer.RelayOptions is { Count: > 0 } offered:
                return new(CheckLevel.Problem, $"Not connected to {name}, but {offered[0].Name} is connected to them and can carry the connection.", HealthFix.RelayViaMember);
            case PeerLink.Offline:
                return own.Strict
                    ? new(CheckLevel.Problem, $"Not connected to {name}. Your router is strict, so a direct connection is unlikely.", TurnFix(own))
                    : new(CheckLevel.Problem, $"Not connected to {name}. They may be offline, or their network is blocking the connection.", HealthFix.CheckTheirNetwork);
            case PeerLink.Reconnecting:
                return new(CheckLevel.Warning, $"The connection to {name} dropped. Yaparr is trying again.", HealthFix.Wait);
            case PeerLink.NotResponding:
                return new(CheckLevel.Problem, $"{name} is connected but is not answering messages. Their app may be frozen or the path to them is dropping packets.", HealthFix.CheckTheirNetwork);
        }

        var quality = Quality(peer);
        string path = peer.Link switch
        {
            PeerLink.Relayed => $"Audio goes through {peer.ViaName ?? "another member"}" + (own.Strict ? " because your router is strict." : "."),
            PeerLink.ViaServer => "Audio goes through the shared relay server, which has limited bandwidth.",
            _ => "Connected directly.",
        };
        var level = quality != null ? CheckLevel.Warning : peer.Link == PeerLink.ViaServer ? CheckLevel.Info : CheckLevel.Ok;
        var text = quality == null ? path : $"{path} {quality}";
        var fix = HealthFix.None;
        if (peer.Link == PeerLink.ViaServer && peer.RelayOptions is { Count: > 0 } options)
        {
            fix = HealthFix.RelayViaMember;
            text += $" {options[0].Name} can carry it instead.";
        }
        else if (peer.Link == PeerLink.ViaServer && quality != null) fix = HealthFix.Wait;   // members take a connection off the server when they can
        else if (peer.Link == PeerLink.Relayed && quality != null && own.TurnSetUp && !own.TurnEnabled) fix = HealthFix.EnableTurn;
        return new(level, text, fix);
    }

    private static HealthFix TurnFix(OwnNetwork own) =>
        !own.TurnSetUp ? HealthFix.SetUpTurn : !own.TurnEnabled ? HealthFix.EnableTurn : HealthFix.None;

    private static string? Quality(PeerHealth peer)
    {
        var parts = new List<string>();
        if (peer.LossRate is { } loss && loss >= BadLoss) parts.Add($"{loss * 100:0}% of their packets are lost, so they will sound broken up.");
        if (peer.RttMs is { } rtt && rtt >= SlowRttMs) parts.Add($"The round trip takes {rtt:0} ms, so replies will lag.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}
