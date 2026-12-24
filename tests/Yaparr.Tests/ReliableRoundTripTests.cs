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

    // ---- only what was lost is sent again ----

    private static List<uint> Pump(ReliableChannel ch, long now)
    {
        var sent = new List<uint>();
        ch.Pump(now, (seq, _, _) => sent.Add(seq));
        return sent;
    }

    private static ReliableChannel Receive(params uint[] arrived)
    {
        var ch = new ReliableChannel();
        foreach (var seq in arrived) ch.OnSegment(seq, last: false, new byte[10], new List<byte[]>());
        return ch;
    }

    [Fact]
    public void Only_the_segment_that_was_lost_is_sent_again_and_at_once()
    {
        var sender = new ReliableChannel();
        for (int i = 0; i < 10; i++) sender.Enqueue(new byte[10]);
        Assert.Equal(10, Pump(sender, 0).Count);
        var receiver = Receive(0, 1, 3, 4, 5, 6, 7, 8, 9);   // 2 is lost

        sender.OnAck(receiver.Expected, 40, receiver.WriteBeyond());
        Assert.Equal(new uint[] { 2 }, Pump(sender, 40));
        Assert.Empty(Pump(sender, 60));                      // the second copy gets time to arrive
        Assert.Equal(1, sender.Pending);
        Assert.Equal(new uint[] { 2 }, Pump(sender, 120));   // that one was lost too
    }

    [Fact]
    public void Segments_a_little_out_of_order_are_not_taken_for_lost()
    {
        var sender = new ReliableChannel();
        for (int i = 0; i < 4; i++) sender.Enqueue(new byte[10]);
        Pump(sender, 0);
        var receiver = Receive(1, 2);
        sender.OnAck(receiver.Expected, 40, receiver.WriteBeyond());
        Assert.Empty(Pump(sender, 40));
    }

    [Fact]
    public void An_older_version_that_names_only_the_first_missing_one_gets_that_one_again_soon()
    {
        var sender = new ReliableChannel();
        for (int i = 0; i < 10; i++) sender.Enqueue(new byte[10]);
        Pump(sender, 0);
        sender.OnAck(2, 40);
        for (int i = 0; i < 2; i++) sender.OnAck(2, 41 + i);
        Assert.Empty(Pump(sender, 43));
        sender.OnAck(2, 44);
        Assert.Equal(new uint[] { 2 }, Pump(sender, 44));
    }

    [Fact]
    public void A_far_end_is_not_sent_everything_twice_before_its_first_answer()
    {
        var sender = new ReliableChannel();
        for (int i = 0; i < 64; i++) sender.Enqueue(new byte[10]);
        int sent = 0;
        for (long now = 0; now < 700; now += 100) sent += Pump(sender, now).Count;
        Assert.InRange(sent, 64, 72);
        // Once it has answered, its distance is known and one that takes as long again is not late.
        sender.OnAck(64, 700);
        for (int i = 0; i < 64; i++) sender.Enqueue(new byte[10]);
        for (long now = 700; now < 1400; now += 100) sent += Pump(sender, now).Count;
        Assert.InRange(sent, 128, 136);
    }

    [Fact]
    public void The_window_does_not_run_away_from_a_segment_that_keeps_getting_lost()
    {
        var sender = new ReliableChannel(window: 256);
        for (int i = 0; i < 4000; i++) sender.Enqueue(new byte[10]);
        uint furthest = 0;
        for (long now = 0; now < 5000; now += 10)
        {
            foreach (var seq in Pump(sender, now)) furthest = Math.Max(furthest, seq);
            var bits = new byte[125];
            Array.Fill(bits, (byte)0xFF);
            sender.OnAck(0, now + 5, bits);   // all but the first arrive, always
        }
        Assert.InRange(furthest, 255u, 512u);
    }

    [Fact]
    public void The_middle_of_a_message_is_confirmed_every_few_segments_and_its_end_at_once()
    {
        var ch = new ReliableChannel();
        var delivered = new List<byte[]>();
        int confirmations = 0;
        for (uint seq = 0; seq < 10; seq++)
        {
            ch.OnSegment(seq, last: seq == 9, new byte[10], delivered);
            if (!ch.ShouldConfirm) { Assert.True(ch.ConfirmationOwed); continue; }
            confirmations++;
            ch.Confirmed();
        }
        Assert.Equal(3, confirmations);   // after 4, 8 and at the end
        Assert.False(ch.ConfirmationOwed);

        ch.OnSegment(11, last: false, new byte[10], delivered);   // 10 is missing: said at once
        Assert.True(ch.ShouldConfirm);
        Assert.Equal(new byte[] { 1 }, ch.WriteBeyond());
    }
}
