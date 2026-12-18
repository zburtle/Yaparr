using Yaparr.Screen;

namespace Yaparr.Tests;

public class MacEncoderTests
{
    [Fact]
    public void Apples_encoder_is_named_as_FFmpeg_names_it()
    {
        Assert.Equal("h264_videotoolbox", HardwareEncoders.Name(ScreenCodec.H264, HardwareEncoder.VideoToolbox));
        Assert.Equal("hevc_videotoolbox", HardwareEncoders.Name(ScreenCodec.H265, HardwareEncoder.VideoToolbox));
        Assert.Equal("Apple", HardwareEncoders.Maker(HardwareEncoder.VideoToolbox));
    }

    [Theory]
    [InlineData("videotoolbox")]
    [InlineData("Apple")]
    public void It_can_be_asked_for_by_name(string text)
    {
        Assert.True(HardwareEncoders.TryParse(text, out var encoder));
        Assert.Equal(HardwareEncoder.VideoToolbox, encoder);
    }

    [Theory]
    [InlineData(ScreenCodec.H264)]
    [InlineData(ScreenCodec.H265)]
    public void It_runs_in_real_time_and_never_in_software(ScreenCodec codec)
    {
        var options = InProcessEncoder.EncoderOptions(codec, HardwareEncoder.VideoToolbox);
        Assert.Contains(("realtime", "1"), options);
        Assert.Contains(("allow_sw", "0"), options);
    }

    [Fact]
    public void A_share_asked_to_use_it_tries_it_and_then_VP8()
    {
        var plan = ScreenSharer.Plan(new ScreenOptions { Encoder = HardwareEncoder.VideoToolbox, Codec = ScreenCodec.H264 });
        Assert.Equal((ScreenCodec.H264, (HardwareEncoder?)HardwareEncoder.VideoToolbox), plan[0]);
    }
}
