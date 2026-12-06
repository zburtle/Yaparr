using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class NetworkHealthTests
{
    private static readonly PeerId Sam = new("sam"), Alex = new("alex"), Me = new("me"), Kim = new("kim");

    private static OwnNetwork Own(NatType nat = NatType.EndpointIndependent, bool canRelay = true, bool turnSetUp = false, bool turnEnabled = false, bool vpn = false) =>
        new(nat, canRelay, turnSetUp, turnEnabled, false, vpn);

    private static PeerHealth Peer(PeerLink link, string? via = null, double? rtt = null, double? loss = null) =>
        new(Sam, "Sam", link, via == null ? null : Alex, via, null, rtt, loss);

    [Fact]
    public void A_good_direct_connection_is_fine()
    {
        var d = HealthDiagnoser.Diagnose(Peer(PeerLink.Direct), Own());
        Assert.Equal(CheckLevel.Ok, d.Level);
        Assert.Equal(HealthFix.None, d.Fix);
    }

    [Fact]
    public void A_connection_through_a_member_names_the_member_and_blames_a_strict_router_only_when_it_is_ours()
    {
        var strict = HealthDiagnoser.Diagnose(Peer(PeerLink.Relayed, "Alex"), Own(NatType.Symmetric, canRelay: false));
        Assert.Contains("Alex", strict.Text);
        Assert.Contains("your router is strict", strict.Text);
        var fine = HealthDiagnoser.Diagnose(Peer(PeerLink.Relayed, "Alex"), Own());
        Assert.Contains("Alex", fine.Text);
        Assert.DoesNotContain("strict", fine.Text);
        Assert.Equal(CheckLevel.Ok, fine.Level);
    }

    [Fact]
    public void The_shared_server_is_noted_as_limited()
    {
        var d = HealthDiagnoser.Diagnose(Peer(PeerLink.ViaServer), Own());
        Assert.Equal(CheckLevel.Info, d.Level);
        Assert.Contains("limited bandwidth", d.Text);
    }

    [Theory]
    [InlineData(0.04, null, false)]
    [InlineData(0.05, null, true)]
    [InlineData(null, 299.0, false)]
    [InlineData(null, 300.0, true)]
    public void Loss_and_a_slow_round_trip_make_it_a_warning_at_their_thresholds(double? loss, double? rtt, bool warns)
    {
        var d = HealthDiagnoser.Diagnose(Peer(PeerLink.Direct, rtt: rtt, loss: loss), Own());
        Assert.Equal(warns ? CheckLevel.Warning : CheckLevel.Ok, d.Level);
    }

    [Fact]
    public void Loss_is_quoted_as_a_percentage()
    {
        var d = HealthDiagnoser.Diagnose(Peer(PeerLink.Direct, loss: 0.12), Own());
        Assert.Contains("12%", d.Text);
    }

    [Fact]
    public void A_lossy_relayed_path_suggests_turn_only_when_it_is_set_up_but_off()
    {
        Assert.Equal(HealthFix.EnableTurn, HealthDiagnoser.Diagnose(Peer(PeerLink.Relayed, "Alex", loss: 0.2), Own(turnSetUp: true)).Fix);
        Assert.Equal(HealthFix.None, HealthDiagnoser.Diagnose(Peer(PeerLink.Relayed, "Alex", loss: 0.2), Own()).Fix);
        Assert.Equal(HealthFix.None, HealthDiagnoser.Diagnose(Peer(PeerLink.Relayed, "Alex", loss: 0.2), Own(turnSetUp: true, turnEnabled: true)).Fix);
    }

    [Theory]
    [InlineData(false, false, HealthFix.SetUpTurn)]
    [InlineData(true, false, HealthFix.EnableTurn)]
    [InlineData(true, true, HealthFix.None)]
    public void Offline_behind_a_strict_router_points_at_turn(bool setUp, bool enabled, HealthFix fix)
    {
        var d = HealthDiagnoser.Diagnose(Peer(PeerLink.Offline), Own(NatType.Symmetric, canRelay: false, turnSetUp: setUp, turnEnabled: enabled));
        Assert.Equal(CheckLevel.Problem, d.Level);
        Assert.Equal(fix, d.Fix);
    }

    [Fact]
    public void A_vpn_or_a_relay_capable_node_is_not_called_strict()
    {
        Assert.False(Own(NatType.Symmetric, canRelay: false, vpn: true).Strict);
        Assert.False(Own(NatType.Symmetric, canRelay: true).Strict);
        Assert.True(Own(NatType.Symmetric, canRelay: false).Strict);
    }

    [Fact]
    public void Offline_on_a_good_network_blames_them_not_us()
    {
        var d = HealthDiagnoser.Diagnose(Peer(PeerLink.Offline), Own());
        Assert.Equal(HealthFix.CheckTheirNetwork, d.Fix);
        Assert.DoesNotContain("strict", d.Text);
    }

    [Fact]
    public void Reconnecting_says_to_wait_and_not_responding_is_a_problem()
    {
        Assert.Equal(HealthFix.Wait, HealthDiagnoser.Diagnose(Peer(PeerLink.Reconnecting), Own()).Fix);
        Assert.Equal(CheckLevel.Problem, HealthDiagnoser.Diagnose(Peer(PeerLink.NotResponding), Own()).Level);
    }

    private static readonly RelayOption[] AlexCanRelay = { new(Alex, "Alex") };

    [Fact]
    public void Someone_we_cannot_reach_but_a_member_can_gets_the_relay_fix_even_behind_a_strict_router()
    {
        var peer = new PeerHealth(Sam, "Sam", PeerLink.Offline, RelayOptions: AlexCanRelay);
        var d = HealthDiagnoser.Diagnose(peer, Own(NatType.Symmetric, canRelay: false, turnSetUp: false));
        Assert.Equal(HealthFix.RelayViaMember, d.Fix);
        Assert.Contains("Alex", d.Text);
    }

    [Fact]
    public void A_connection_on_the_shared_server_offers_a_member_instead()
    {
        var peer = new PeerHealth(Sam, "Sam", PeerLink.ViaServer, RelayOptions: AlexCanRelay);
        var d = HealthDiagnoser.Diagnose(peer, Own());
        Assert.Equal(HealthFix.RelayViaMember, d.Fix);
        Assert.Contains("Alex can carry it instead", d.Text);
        Assert.Equal(HealthFix.None, HealthDiagnoser.Diagnose(peer with { RelayOptions = null }, Own()).Fix);
    }

    [Fact]
    public void A_slow_round_trip_is_reported_with_its_figure()
    {
        var d = HealthDiagnoser.Diagnose(Peer(PeerLink.Direct, rtt: 450), Own());
        Assert.Equal(CheckLevel.Warning, d.Level);
        Assert.Contains("450 ms", d.Text);
    }

    private static RoomGraph Graph(params (PeerId, PeerId)[] edges) => new("room",
        new[] { new GraphNode(Me, "You", true), new GraphNode(Sam, "Sam", false), new GraphNode(Alex, "Alex", false), new GraphNode(Kim, "Kim", false) },
        edges.Select(e => new GraphEdge(e.Item1, e.Item2)).ToList());

    [Fact]
    public void A_connected_room_is_one_group()
    {
        var g = Graph((Me, Alex), (Alex, Sam), (Sam, Kim));
        Assert.False(g.IsSplit);
        Assert.Equal("Everyone in the room can reach everyone else.", g.Describe());
    }

    [Fact]
    public void A_split_room_lists_who_is_cut_off_and_puts_our_group_first()
    {
        var g = Graph((Me, Alex), (Sam, Kim));
        Assert.True(g.IsSplit);
        Assert.Equal(2, g.Groups.Count);
        Assert.Contains(g.Groups[0], n => n.IsSelf);
        var text = g.Describe();
        Assert.Contains("split into 2 groups", text);
        Assert.Contains("Sam", text);
        Assert.Contains("Kim", text);
    }

    [Fact]
    public void A_member_nobody_reaches_is_a_group_of_its_own()
    {
        var g = Graph((Me, Alex), (Alex, Kim));
        Assert.Equal(2, g.Groups.Count);
        Assert.Equal(new[] { "Sam" }, g.Groups[1].Select(n => n.Name));
    }

    [Fact]
    public void An_empty_room_says_nobody_is_here()
    {
        var g = new RoomGraph("r", new[] { new GraphNode(Me, "You", true) }, Array.Empty<GraphEdge>());
        Assert.Equal("Nobody else is here.", g.Describe());
    }

    [Fact]
    public async Task A_node_reports_health_and_a_room_graph_for_a_connected_member()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "a");
        using var b = TestUtil.NewNode(hub, "b");
        var ra = await a.JoinRoomAsync("health");
        await b.JoinRoomAsync("health");
        await TestUtil.WaitFor(() => ra.Members.Count == 1);

        var health = a.GetNetworkHealth(_ => 0.0);
        var (peer, diagnosis) = Assert.Single(health);
        Assert.Equal(PeerLink.Direct, peer.Link);
        Assert.Equal(CheckLevel.Ok, diagnosis.Level);

        var graph = a.GetRoomGraph(ra.RoomId);
        Assert.NotNull(graph);
        Assert.Equal(2, graph!.Nodes.Count);
        Assert.False(graph.IsSplit);
        Assert.Null(a.GetRoomGraph("no such room"));
    }

    [Fact]
    public async Task A_connection_measures_its_round_trip_from_confirmed_messages()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "a");
        using var b = TestUtil.NewNode(hub, "b");
        var ra = await a.JoinRoomAsync("rtt");
        await b.JoinRoomAsync("rtt");
        await TestUtil.WaitFor(() => ra.Members.Count == 1);
        await TestUtil.WaitFor(() => a.GetNetworkHealth().Any(h => h.Health.RttMs != null), 10_000);
        var rtt = a.GetNetworkHealth().Single().Health.RttMs!.Value;
        Assert.InRange(rtt, 0, 1000);   // same machine: far less in practice, but a loaded test host can be slow
    }

    [Fact]
    public async Task A_relay_can_be_requested_at_once_for_someone_a_member_can_reach()
    {
        var hub = new InMemoryDiscoveryHub();
        using var relay = TestUtil.NewNode(hub, "relay", relayCapable: true);
        // A long wait, so that what connects them is the request and not the automatic fallback.
        using var a = TestUtil.NewNode(hub, "a", fallbackDelay: TimeSpan.FromMinutes(10));
        using var b = TestUtil.NewNode(hub, "b", fallbackDelay: TimeSpan.FromMinutes(10));
        a.Mux.OutboundFilter = (_, to) => to.Port != b.LocalPort;
        b.Mux.OutboundFilter = (_, to) => to.Port != a.LocalPort;
        await relay.JoinRoomAsync("mesh");
        await a.JoinRoomAsync("mesh");
        await b.JoinRoomAsync("mesh");
        await TestUtil.WaitFor(() => a.Network.Get(relay.Id) != null && b.Network.Get(relay.Id) != null);
        await TestUtil.WaitFor(() => a.GetNetworkHealth().Any(h => h.Health.Id == b.Id && h.Health.RelayOptions is { Count: > 0 }), 10_000);

        var (health, diagnosis) = a.GetNetworkHealth().Single(h => h.Health.Id == b.Id);
        Assert.Equal(HealthFix.RelayViaMember, diagnosis.Fix);
        Assert.Equal(relay.Id, health.RelayOptions![0].Id);
        Assert.Null(a.Network.Get(b.Id));

        Assert.Equal(RelayRequestResult.Connected, await a.RequestRelayAsync(b.Id, relay.Id));
        Assert.Equal(relay.Id, a.Network.Get(b.Id)!.RelayedVia);
        Assert.Equal(RelayRequestResult.NotNeeded, await a.RequestRelayAsync(b.Id));
    }

    [Fact]
    public async Task A_relay_request_says_why_it_cannot_be_made()
    {
        var hub = new InMemoryDiscoveryHub();
        using var off = TestUtil.NewNode(hub, "off", relaying: false);
        using var a = TestUtil.NewNode(hub, "a");
        Assert.Equal(RelayRequestResult.RelayingOff, await off.RequestRelayAsync(Sam));
        Assert.Equal(RelayRequestResult.NoMemberCanRelay, await a.RequestRelayAsync(Sam));
        Assert.Equal(RelayRequestResult.NotPossible, await a.RequestRelayAsync(a.Id));
    }
}
