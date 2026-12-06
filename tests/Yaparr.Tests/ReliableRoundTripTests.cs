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

    [Fact]
    public void Segments_sent_again_are_counted_apart_from_those_sent_once()
    {
        var ch = new ReliableChannel();
        for (int i = 0; i < 3; i++) ch.Enqueue(new byte[10]);
        ch.Pump(0, (_, _, _) => { });
        Assert.Equal((3L, 0L), ch.Transmissions);
        ch.Pump(400, (_, _, _) => { });   // all three past their timeout
        Assert.Equal((3L, 3L), ch.Transmissions);
    }

    [Fact]
    public void The_counts_are_halved_once_enough_have_been_sent_so_that_they_follow_recent_loss()
    {
        var ch = new ReliableChannel(window: 1024);
        for (int i = 0; i < 401; i++) ch.Enqueue(new byte[10]);
        ch.Pump(0, (_, _, _) => { });
        var (sent, resent) = ch.Transmissions;
        Assert.InRange(sent, 200, 400);
        Assert.Equal(0, resent);
    }
}
