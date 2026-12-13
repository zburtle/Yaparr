using System.Net;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

// The network test agent's clock comparison: viewers time the sharer's clock by pings, so that a frame's delay does not include
// the difference between two machines' clocks.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class ClockSyncTests
{
    [Fact]
    public async Task The_difference_between_two_clocks_is_found_by_pinging()
    {
        var options = new PeerNetworkOptions();
        using var viewerId = PeerIdentity.Generate();
        using var sharerId = PeerIdentity.Generate();
        using var viewerMux = new UdpMux();
        using var sharerMux = new UdpMux();
        using var viewer = new PeerNetwork(viewerId, viewerMux, options);
        using var sharer = new PeerNetwork(sharerId, sharerMux, options);
        // The sharer's clock is five seconds ahead.
        var asking = new ClockSync(viewer);
        _ = new ClockSync(sharer, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000);
        viewerMux.Start(); sharerMux.Start();
        viewer.Connect(new IPEndPoint(IPAddress.Loopback, sharerMux.LocalPort), sharerId.Id);

        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (asking.Best == null && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            asking.Ask(sharerId.Id);
            await Task.Delay(50);
        }

        var best = Assert.NotNull(asking.Best);
        // Never further out than half the round trip, plus the millisecond each clock is read to.
        Assert.InRange(best.OffsetMs, 5000 - best.RoundTripMs / 2.0 - 2, 5000 + best.RoundTripMs / 2.0 + 2);
    }

    [Fact]
    public void The_ping_with_the_shortest_round_trip_is_the_one_believed()
    {
        using var id = PeerIdentity.Generate();
        using var mux = new UdpMux();
        using var network = new PeerNetwork(id, mux, new PeerNetworkOptions());
        var clocks = new ClockSync(network);
        Assert.Null(clocks.Best);

        // The other clock is 1000 ms ahead. First a ping held up 200 ms on the way there only: 100 ms out.
        clocks.Add(sent: 0, arrived: 1220, answered: 1220, back: 240);
        Assert.Equal((1100.0, 240L), clocks.Best);
        // A clean one.
        clocks.Add(sent: 500, arrived: 1520, answered: 1521, back: 541);
        Assert.Equal((1000.0, 40L), clocks.Best);
        // A later, slower one does not replace it, and one that went and came back in less than no time is a clock being set.
        clocks.Add(sent: 900, arrived: 2100, answered: 2100, back: 1300);
        clocks.Add(sent: 950, arrived: 2000, answered: 2100, back: 960);
        Assert.Equal((1000.0, 40L), clocks.Best);
    }
}
