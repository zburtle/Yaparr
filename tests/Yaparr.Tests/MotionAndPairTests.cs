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
}
