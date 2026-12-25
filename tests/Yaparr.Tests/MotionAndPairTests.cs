using Yaparr.Screen;
using Yaparr.Voice;

namespace Yaparr.Tests;

/// <summary>The savings on what is sent: telling a still screen from a moving one, two voice frames in a packet, and silence in a shared sound.</summary>
public class MotionAndPairTests
{
    [Theory]
    [InlineData(500, false)]    // a caret that blinks
    [InlineData(125, false)]    // someone typing fast
    [InlineData(33, true)]      // a film
    public void A_screen_is_moving_when_most_of_its_pictures_change(int msBetweenChanges, bool moving)
    {
        var meter = new MotionMeter();
        bool said = false;
        long nextChange = 0;
        for (long now = 0; now < 10_000; now += 16)
        {
            bool changed = now >= nextChange;
            if (changed) nextChange += msBetweenChanges;
            said = meter.Note(changed, now);
        }
        Assert.Equal(moving, said);
    }

    [Fact]
    public void Two_frames_in_a_packet_come_out_as_they_went_in()
    {
        var packet = new byte[200];
        int length = VoicePacket.WritePair(packet, 7, 65535, 1920, true, new byte[] { 1, 2, 3 }, new byte[] { 4, 5 });
        var sent = packet.AsSpan(0, length);

        Assert.True(VoicePacket.TryParse(sent, out var tag, out var seq, out var marker, out var payload));
        Assert.Equal((7u, (ushort)65535, true), (tag, seq, marker));
        Assert.True(VoicePacket.TrySplit(sent, payload, out var first, out var second));
        Assert.Equal(new byte[] { 1, 2, 3 }, first.ToArray());
        Assert.Equal(new byte[] { 4, 5 }, second.ToArray());

        // Cut short, it is refused rather than read past its end.
        Assert.False(VoicePacket.TrySplit(sent[..(VoicePacket.HeaderSize + 4)], sent[VoicePacket.HeaderSize..(VoicePacket.HeaderSize + 4)], out _, out _));
    }

    [Fact]
    public void A_still_screen_is_sent_until_it_is_sharp_and_then_once_a_second_until_it_changes()
    {
        var rest = new StillRest();
        int Sent(long from, long to, long keyAt = 0, int every = 10)
        {
            int sent = 0;
            for (long now = from; now < to; now += every) if (!rest.CanLeaveOut(changed: now == from, now, now >= keyAt ? keyAt : 0)) sent++;
            return sent;
        }
        Assert.Equal(200, Sent(10_000, 12_000));
        Assert.Equal(200 + 8, Sent(20_000, 30_000));                        // at 22.99, 23.99 ... 29.99 s; the change goes out at once and settles again
        Assert.InRange(Sent(40_000, 50_000, keyAt: 45_000), 400, 412);      // so does a key frame, which is a rougher picture
        Assert.InRange(Sent(60_000, 80_000, every: 100), 120, 130);         // at ten a second it takes twelve seconds to sharpen as much
    }

    [Fact]
    public void Several_frames_of_a_screens_sound_come_out_of_a_packet_as_they_went_in()
    {
        var frames = new List<byte[]> { new byte[] { 0xFC, 1, 2 }, new byte[] { 0xFC }, new byte[] { 0xFC, 3 } };
        var packet = StreamAudioPacket.Write(65534, frames);
        Assert.Equal(StreamAudioPacket.Size(frames.Take(2).ToList(), 2), packet.Length);
        Assert.True(StreamAudioPacket.TryRead(packet, out var seq, out var read));
        Assert.Equal(65534, seq);
        Assert.Equal(frames, read.Select(f => f.ToArray()));

        // One alone has no more around it than before, and is what an earlier build sent.
        var single = StreamAudioPacket.Write(7, frames.Take(1).ToList());
        Assert.Equal(new byte[] { 0, 7, 0xFC, 1, 2 }, single);
        Assert.True(StreamAudioPacket.TryRead(single, out _, out read));
        Assert.Single(read);

        // Whatever is cut off or made up is refused rather than read past its end.
        for (int length = 0; length < packet.Length; length++) StreamAudioPacket.TryRead(packet.AsMemory(0, length), out _, out _);
        Assert.False(StreamAudioPacket.TryRead(packet.AsMemory(0, 6), out _, out _));
        Assert.False(StreamAudioPacket.TryRead(new byte[] { 0, 0, 0xFF, 0, 1, 0, 1, 9, 9, 9 }, out _, out _));
        Assert.False(StreamAudioPacket.TryRead(new byte[] { 0, 0, 0x03, 0 }, out _, out _));
    }
}
