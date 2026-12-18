using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Two strict routers meeting by sending to the ports each other's router gives next (<see cref="PortPunch"/>).</summary>
public class PortPunchModelTests
{
    // A router of the strict kind: a new public port for each new destination, counting up by a step, and letting back in only what comes
    // from a destination it has sent to. Other things it is asked to send in between take ports too (strays).
    private sealed class Router(int first, int stride)
    {
        private int _next = first;
        private readonly Dictionary<int, int> _mapped = new();   // destination port -> the public port it was given
        public int Peek => _next;
        public int Send(int destination)
        {
            if (!_mapped.TryGetValue(destination, out var port)) { port = _next; _next += stride; _mapped[destination] = port; }
            return port;
        }
        public void Stray(int count) => _next += count * stride;
        /// <summary>Whether a packet from public port <paramref name="from"/> of the other side, aimed at our public port <paramref name="at"/>, gets in.</summary>
        public bool Lets(int from, int at) => _mapped.Any(kv => kv.Key == from && kv.Value == at);
    }

    private static readonly IPAddress Address = IPAddress.Parse("203.0.113.7");

    // Both sides measure, then send to the other's predicted ports in order, one packet each. True when a packet from one side gets through the other.
    private static bool Meet(Router a, Router b, int strayA = 0, int strayB = 0, int aStride = 1, int bStride = 1)
    {
        var predA = PortPrediction.FromTwo(Address, a.Send(10_001), a.Send(10_002))!;   // two destinations the router has not been given before
        var predB = PortPrediction.FromTwo(Address, b.Send(20_001), b.Send(20_002))!;
        a.Stray(strayA);
        b.Stray(strayB);
        var aSent = predB.Ports(PortPunch.Targets).Select(p => (To: p, From: a.Send(p))).ToList();
        var bSent = predA.Ports(PortPunch.Targets).Select(p => (To: p, From: b.Send(p))).ToList();
        return aSent.Any(s => b.Lets(s.From, s.To)) && bSent.Any(s => a.Lets(s.From, s.To));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(3, 1)]
    public void Routers_that_count_up_meet_when_nothing_else_took_a_port_between(int aStride, int bStride) =>
        Assert.True(Meet(new Router(41_000, aStride), new Router(52_000, bStride)));

    [Fact]
    public void A_port_given_to_someone_else_between_the_measurement_and_the_sending_spoils_a_try()
    {
        Assert.False(Meet(new Router(41_000, 1), new Router(52_000, 1), strayA: 1));
        Assert.False(Meet(new Router(41_000, 1), new Router(52_000, 1), strayB: 3));
    }

    [Fact]
    public void Counting_up_is_told_from_two_answers_and_random_ports_are_not()
    {
        var up = PortPrediction.FromTwo(Address, 41_000, 41_002)!;
        Assert.Equal(41_004, up.Next);
        Assert.Equal(2, up.Stride);
        Assert.Equal(new[] { 41_004, 41_006, 41_008 }, up.Ports(3));

        Assert.Null(PortPrediction.FromTwo(Address, 41_000, 41_000));   // the same port again: a mapping that was there already
        Assert.Null(PortPrediction.FromTwo(Address, 41_000, 40_000));   // going down
        Assert.Null(PortPrediction.FromTwo(Address, 41_000, 53_127));   // a jump
    }

    [Fact]
    public void A_prediction_survives_being_sent_and_bad_ones_are_refused()
    {
        var p = new PortPrediction(Address, 41_004, 2);
        Assert.Equal(p, PortPrediction.Decode(p.Encode()));
        Assert.Null(PortPrediction.Decode("203.0.113.7|41004|0"));
        Assert.Null(PortPrediction.Decode("203.0.113.7|41004|40"));
        Assert.Null(PortPrediction.Decode("203.0.113.7|80|1"));
        Assert.Null(PortPrediction.Decode("not an address|41004|1"));
        Assert.Null(PortPrediction.Decode("::1|41004|1"));
        Assert.Null(PortPrediction.Decode("203.0.113.7|41004"));
    }

    [Fact]
    public void The_ports_stop_at_the_end_of_the_range()
    {
        Assert.Equal(new[] { 65_533, 65_535 }, new PortPrediction(Address, 65_533, 2).Ports(5));
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class PortPunchTests
{
    [Fact]
    public async Task Two_strict_members_reached_through_a_relay_send_to_each_others_next_ports_and_move_to_a_direct_connection()
    {
        var hub = new InMemoryDiscoveryHub();
        using var relay = TestUtil.NewNode(hub, "relay", relayCapable: true, fallbackDelay: TimeSpan.FromSeconds(1));
        using var a = TestUtil.NewNode(hub, "a", fallbackDelay: TimeSpan.FromSeconds(1));
        using var b = TestUtil.NewNode(hub, "b", fallbackDelay: TimeSpan.FromSeconds(1));
        bool open = false;
        a.Mux.OutboundFilter = (_, to) => open || to.Port != b.LocalPort;
        b.Mux.OutboundFilter = (_, to) => open || to.Port != a.LocalPort;
        a.StrictRouterOverride = true;
        b.StrictRouterOverride = true;

        // Each says its next ports start two below the port it really sends from, so the third of its aimed-at ports is the right one.
        var loopback = IPAddress.Loopback;
        a.PunchMeasureOverride = () => Task.FromResult<PortPrediction?>(new PortPrediction(loopback, a.LocalPort - 2, 1));
        b.PunchMeasureOverride = () => Task.FromResult<PortPrediction?>(new PortPrediction(loopback, b.LocalPort - 2, 1));
        var sentByA = new List<int>();
        var sentByB = new List<int>();
        a.AnnounceRelayCapability();
        b.AnnounceRelayCapability();
        a.PunchSent = (_, ports) => { sentByA.AddRange(ports); open = true; };
        b.PunchSent = (_, ports) => { sentByB.AddRange(ports); open = true; };

        await relay.JoinRoomAsync("mesh");
        await a.JoinRoomAsync("mesh");
        await b.JoinRoomAsync("mesh");

        await TestUtil.WaitFor(() => a.Network.Get(b.Id) is { IsRelayed: true } && b.Network.Get(a.Id) is { IsRelayed: true }, 20_000);
        // Then the try: each side aimed at the other's predicted ports, in order, and the direct connection took over.
        await TestUtil.WaitFor(() => a.Network.Get(b.Id) is { IsRelayed: false, State: ConnectionState.Established }, 30_000);
        Assert.Equal(Enumerable.Range(b.LocalPort - 2, PortPunch.Targets), sentByA.Take(PortPunch.Targets));
        Assert.Equal(Enumerable.Range(a.LocalPort - 2, PortPunch.Targets), sentByB.Take(PortPunch.Targets));
        await TestUtil.WaitFor(() => a.PunchCounts.Worked + b.PunchCounts.Worked > 0, 10_000);
    }

    [Fact]
    public async Task Nothing_is_tried_when_one_side_is_not_behind_a_strict_router()
    {
        var hub = new InMemoryDiscoveryHub();
        using var relay = TestUtil.NewNode(hub, "relay", relayCapable: true, fallbackDelay: TimeSpan.FromSeconds(1));
        using var a = TestUtil.NewNode(hub, "a", fallbackDelay: TimeSpan.FromSeconds(1));
        using var b = TestUtil.NewNode(hub, "b", fallbackDelay: TimeSpan.FromSeconds(1));
        a.Mux.OutboundFilter = (_, to) => to.Port != b.LocalPort;
        b.Mux.OutboundFilter = (_, to) => to.Port != a.LocalPort;
        a.StrictRouterOverride = true;
        b.StrictRouterOverride = false;
        a.PunchMeasureOverride = b.PunchMeasureOverride = () => throw new InvalidOperationException("measured");

        await relay.JoinRoomAsync("mesh");
        await a.JoinRoomAsync("mesh");
        await b.JoinRoomAsync("mesh");
        await TestUtil.WaitFor(() => a.Network.Get(b.Id) is { IsRelayed: true } && b.Network.Get(a.Id) is { IsRelayed: true }, 20_000);
        await Task.Delay(3000);

        Assert.Equal((0L, 0L), a.PunchCounts);
        Assert.Equal((0L, 0L), b.PunchCounts);
        Assert.True(a.Network.Get(b.Id)!.IsRelayed);
    }
}
