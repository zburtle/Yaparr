using Yaparr.Chat;
using Yaparr.Screen;

namespace Yaparr.Tests;

/// <summary>A share keeps to the video formats its viewers can play (<see cref="VideoFormats"/>, <see cref="ViewerFormats"/>).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class ViewerFormatsTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static List<(ScreenCodec, HardwareEncoder?)> Plan() => new()
    {
        (ScreenCodec.H265, HardwareEncoder.Nvenc), (ScreenCodec.H264, HardwareEncoder.Nvenc), (ScreenCodec.Vp8, null),
    };

    [Fact]
    public void A_format_a_viewer_cannot_play_is_left_out_and_said()
    {
        var formats = new ViewerFormats();
        Assert.Equal(new[] { ScreenCodec.H264, ScreenCodec.Vp8 }, formats.Filter(Plan(), VideoFormats.Av1).Select(p => p.Codec));
        Assert.Equal(VideoFormats.H265, formats.LeftOut);
        Assert.StartsWith("H.265 left out", formats.Note);

        Assert.Equal(3, formats.Filter(Plan(), VideoFormats.All).Count);
        Assert.Null(formats.Note);
    }

    [Fact]
    public void The_encoder_starts_again_at_once_when_a_viewer_cannot_play_it_and_only_later_to_go_back()
    {
        var formats = new ViewerFormats();
        formats.Filter(Plan(), VideoFormats.All);
        Assert.False(formats.ShouldRestart(ScreenCodec.H265, VideoFormats.All, 0));
        Assert.True(formats.ShouldRestart(ScreenCodec.H265, VideoFormats.None, 1000));

        formats.Filter(Plan(), VideoFormats.None);
        Assert.False(formats.ShouldRestart(ScreenCodec.H264, VideoFormats.None, 2000));
        Assert.False(formats.ShouldRestart(ScreenCodec.H264, VideoFormats.H265, 3000));
        Assert.False(formats.ShouldRestart(ScreenCodec.H264, VideoFormats.None, 20_000));   // another such viewer came: the wait starts over
        Assert.False(formats.ShouldRestart(ScreenCodec.H264, VideoFormats.H265, 25_000));
        Assert.False(formats.ShouldRestart(ScreenCodec.H264, VideoFormats.H265, 25_000 + ViewerFormats.ReturnAfterMs - 1));
        Assert.True(formats.ShouldRestart(ScreenCodec.H264, VideoFormats.H265, 25_000 + ViewerFormats.ReturnAfterMs));
    }

    [Fact]
    public async Task The_sharer_learns_what_its_viewers_can_play()
    {
        using var c = await MediaTreeTests.Cluster.StartAsync(3, fanout: 2, rootFanout: 2);
        c.Nodes[1].ScreenDecodes = VideoFormats.All;   // the third says nothing, as an older version does
        using var source = c.Root.StartMedia(c.Rooms[0], "screen", "screen", kbps: 1000);
        Assert.Equal(VideoFormats.All, source.ViewersDecode);   // nobody watching
        var views = await c.WatchAllAsync(source.Info.Id);
        try
        {
            await TestUtil.WaitFor(() => source.ViewersDecode == VideoFormats.None, 15_000);
            c.Nodes[2].ScreenDecodes = VideoFormats.Av1;   // said later, while connected
            await TestUtil.WaitFor(() => source.ViewersDecode == VideoFormats.Av1, 15_000);
        }
        finally { foreach (var v in views) v.Dispose(); }
    }

    [Fact]
    public async Task A_real_share_leaves_H265_for_a_viewer_who_cannot_play_it()
    {
        if (!OperatingSystem.IsWindows() || !FfmpegLibraries.IsAvailable || !ScreenFeatures.H265) return;
        if (Displays.List().FirstOrDefault() is not { } display) return;
        var options = new ScreenOptions
        {
            Display = display, X11Display = null, Fps = 30, Kbps = 3000, KeyFrameSeconds = 1, MaxWidth = 1280, MaxHeight = 720,
            Encoder = HardwareEncoder.Nvenc, CaptureOnCard = true,
        };
        using var c = await MediaTreeTests.Cluster.StartAsync(2, fanout: 2, rootFanout: 2);
        c.Nodes[1].ScreenDecodes = VideoFormats.All;
        using var sharer = ScreenSharer.Start(c.Root, c.Rooms[0], "Test screen", options);
        try { await TestUtil.WaitFor(() => sharer.Frames >= 30, 30_000); }
        catch (TimeoutException) { output.WriteLine(sharer.Describe()); throw; }
        if (sharer.Codec != ScreenCodec.H265) return;   // no card here that encodes H.265
        Assert.Null(sharer.CompatibilityNote);

        var codecs = new System.Collections.Concurrent.ConcurrentQueue<ScreenCodec>();
        var views = await c.WatchAllAsync(sharer.Source.Info.Id);
        try
        {
            views[0].FrameReceived += f => { if (f.IsKey && ScreenCodecs.TryGetKeyFrame(f.Data.Span, out var codec, out _, out _)) codecs.Enqueue(codec); };
            await TestUtil.WaitFor(() => codecs.Contains(ScreenCodec.H265), 15_000);

            c.Nodes[1].ScreenDecodes = VideoFormats.None;
            await TestUtil.WaitFor(() => codecs.Contains(ScreenCodec.H264), 15_000);
            Assert.StartsWith("H.265 left out", sharer.CompatibilityNote);
            Assert.Null(sharer.FallbackReason);

            c.Nodes[1].ScreenDecodes = VideoFormats.All;
            codecs.Clear();
            await TestUtil.WaitFor(() => codecs.Contains(ScreenCodec.H265), (int)ViewerFormats.ReturnAfterMs + 20_000);
            Assert.Null(sharer.CompatibilityNote);
        }
        catch (TimeoutException) { output.WriteLine(sharer.Describe()); throw; }
        finally { foreach (var v in views) v.Dispose(); }
    }
}
