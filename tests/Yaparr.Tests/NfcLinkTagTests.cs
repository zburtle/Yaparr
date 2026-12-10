using System.Text;
using Yaparr.AppCore;

namespace Yaparr.Tests;

public class NfcLinkTagTests
{
    private static readonly string Link = DeepLink.ChatLink(new string('a', 64));

    private static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", ""));

    // What a phone does to read a tag: pick the tag application, read what the tag offers, then read the message in pieces.
    private static string ReadAsAPhoneWould(NfcLinkTag tag, int pieceSize)
    {
        Assert.Equal(Hex("9000"), tag.Answer(Hex("00A40400 07 D2760000850101 00")));
        Assert.Equal(Hex("9000"), tag.Answer(Hex("00A4000C 02 E103")));
        var capabilities = tag.Answer(Hex("00B00000 0F"));
        Assert.Equal(17, capabilities.Length);
        Assert.Equal(Hex("E104"), capabilities[9..11]);

        Assert.Equal(Hex("9000"), tag.Answer(Hex("00A4000C 02 E104")));
        var header = tag.Answer(Hex("00B00000 02"));
        int length = (header[0] << 8) | header[1];
        var message = new List<byte>();
        while (message.Count < length)
        {
            int offset = 2 + message.Count;
            var piece = tag.Answer(new byte[] { 0x00, 0xB0, (byte)(offset >> 8), (byte)offset, (byte)Math.Min(pieceSize, length - message.Count) });
            Assert.Equal(Hex("9000"), piece[^2..]);
            message.AddRange(piece[..^2]);
        }

        Assert.Equal(new byte[] { 0xD1, 0x01 }, message.Take(2));
        Assert.Equal(message.Count - 4, message[2]);
        Assert.Equal((byte)'U', message[3]);
        Assert.Equal(0x04, message[4]);
        return "https://" + Encoding.UTF8.GetString(message.Skip(5).ToArray());
    }

    [Theory]
    [InlineData(255)]
    [InlineData(16)]
    public void A_phone_reading_the_tag_gets_the_link(int pieceSize)
    {
        var tag = new NfcLinkTag(Link);
        Assert.False(tag.WasRead);
        Assert.Equal(Link, ReadAsAPhoneWould(tag, pieceSize));
        Assert.True(tag.WasRead);
    }

    [Fact]
    public void Nothing_is_given_before_the_tag_application_is_picked()
    {
        var tag = new NfcLinkTag(Link);
        Assert.Equal(Hex("6A82"), tag.Answer(Hex("00A4000C 02 E104")));
        Assert.Equal(Hex("6A82"), tag.Answer(Hex("00B00000 0F")));
        Assert.Equal(Hex("6A82"), tag.Answer(Hex("00A40400 07 A0000000041010 00")));
    }

    [Fact]
    public void Writing_and_nonsense_are_refused()
    {
        var tag = new NfcLinkTag(Link);
        ReadAsAPhoneWould(tag, 255);
        Assert.Equal(Hex("6D00"), tag.Answer(Hex("00D60000 01 00")));
        Assert.Equal(Hex("6D00"), tag.Answer(Array.Empty<byte>()));
        Assert.Equal(Hex("6B00"), tag.Answer(Hex("00B07FFF 0F")));
        Assert.Equal(Hex("6A82"), tag.Answer(Hex("00A40400 FF")));
    }
}
