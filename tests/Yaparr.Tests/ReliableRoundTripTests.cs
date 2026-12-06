using Yaparr.Transport;

namespace Yaparr.Tests;

public class ReliableRoundTripTests
{
    [Fact]
    public void A_confirmation_gives_the_time_it_took_and_the_shortest_of_several_is_used()
    {
        var ch = new ReliableChannel();
        ch.Enqueue(new byte[10]);
        ch.Pump(1000, (_, _, _) => { });
        ch.Enqueue(new byte[10]);
        ch.Pump(1030, (_, _, _) => { });
        Assert.Equal(40, ch.OnAck(2, 1070));   // first took 70 ms, second 40 ms
    }

    [Fact]
    public void A_segment_sent_again_gives_no_figure_because_the_confirmation_may_be_for_either_copy()
    {
        var ch = new ReliableChannel();
        ch.Enqueue(new byte[10]);
        ch.Pump(0, (_, _, _) => { });
        ch.Pump(400, (_, _, _) => { });   // past the first timeout: sent again
        Assert.Null(ch.OnAck(1, 450));
    }

    [Fact]
    public void Nothing_to_confirm_gives_no_figure()
    {
        var ch = new ReliableChannel();
        Assert.Null(ch.OnAck(5, 100));
    }
}
