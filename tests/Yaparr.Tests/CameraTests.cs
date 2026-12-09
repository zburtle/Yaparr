using Yaparr.Screen;

namespace Yaparr.Tests;

/// <summary>The camera of a video call: the options that name one, and (with a camera and FFmpeg's libraries with the camera devices, ffmpeg-12 or newer) a real capture.</summary>
public class CameraTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly CameraDevice Fake = new("dshow", "@device_pnp_test", "Test camera");

    internal static ScreenOptions Options(CameraDevice camera) => new()
    {
        Camera = camera, X11Display = null, Fps = 24, Kbps = 800, KeyFrameSeconds = 1, MaxWidth = 640, MaxHeight = 360,
    };

    [Fact]
    public void A_camera_is_enough_to_share_and_is_sent_without_sound()
    {
        Options(Fake).Validate();
        Assert.Throws<ArgumentException>(() => new ScreenOptions { Camera = Fake, ShareSound = true }.Validate());
        Assert.Throws<ArgumentException>(() => new ScreenOptions { X11Display = null }.Validate());
    }

    [Fact]
    public void A_lower_level_of_quality_keeps_the_camera()
    {
        var lower = Options(Fake).WithQuality(400, 15, 480, 270);
        Assert.Same(Fake, lower.Camera);
        Assert.Equal((400, 15, 480, 270), (lower.Kbps, lower.Fps, lower.MaxWidth, lower.MaxHeight));
    }

    [Fact]
    public void DirectShow_opens_a_camera_by_video_and_its_name_and_Video4Linux_by_its_path()
    {
        Assert.Equal("video=@device_pnp_test", Fake.Url);
        Assert.Equal("/dev/video0", new CameraDevice("v4l2", "/dev/video0", "Webcam").Url);
        Assert.Equal("Test camera", Fake.ToString());
    }

    [Fact]
    public void Listing_the_cameras_never_throws()
    {
        var cameras = Cameras.List();
        output.WriteLine(Cameras.WhyNotSupported ?? $"{cameras.Count} camera(s): " + string.Join(", ", cameras.Select(c => $"{c.Description} ({c.Name})")));
        Assert.All(cameras, c => Assert.False(string.IsNullOrEmpty(c.Name)));
    }

}

/// <summary>A real camera, when this computer has one and FFmpeg's libraries have the camera devices (ffmpeg-12 or newer); nothing otherwise.</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class CameraCaptureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static ScreenOptions Options(CameraDevice camera) => CameraTests.Options(camera);

    [Fact]
    public async Task A_real_camera_gives_even_sized_NV12_pictures_within_the_box()
    {
        if (Cameras.WhyNotSupported != null || Cameras.List().FirstOrDefault() is not { } camera) { output.WriteLine("no camera here"); return; }
        using var capture = new InProcessCapture(Options(camera));
        output.WriteLine(capture.Graph);
        await capture.WaitForFirstAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.True(capture.Width is >= 16 and <= 640 && capture.Height is >= 16 and <= 360, $"{capture.Width}x{capture.Height}");
        Assert.True(capture.Width % 2 == 0 && capture.Height % 2 == 0);
        using var picture = capture.TakeNewest(out bool isNew, out _);
        Assert.NotNull(picture);
        Assert.True(isNew);
        Assert.Null(capture.EndedBecause);
    }

    [Fact]
    public async Task A_camera_in_a_call_is_a_stream_of_its_own_kind_that_a_viewer_receives()
    {
        if (Cameras.WhyNotSupported != null || Cameras.List().FirstOrDefault() is not { } camera) { output.WriteLine("no camera here"); return; }
        using var cluster = await MediaTreeTests.Cluster.StartAsync(2, fanout: 2, rootFanout: 2);
        using var sharer = ScreenSharer.StartCamera(cluster.Root, cluster.Rooms[0], "Test camera", Options(camera));
        await TestUtil.WaitFor(() => cluster.Rooms[1].MediaGroups.Any(g => g.Kind == ScreenSharer.CameraKind), 10_000);
        Assert.DoesNotContain(cluster.Rooms[1].MediaGroups, g => g.Kind == "screen");
        try { await TestUtil.WaitFor(() => sharer.Frames >= 24, 30_000); }
        catch (TimeoutException) { output.WriteLine(sharer.Describe()); throw; }
    }

    [Fact]
    public async Task With_background_blur_turned_on_and_off_while_it_runs_the_camera_keeps_sending()
    {
        if (Cameras.WhyNotSupported != null || Cameras.List().FirstOrDefault() is not { } camera) { output.WriteLine("no camera here"); return; }
        using var cluster = await MediaTreeTests.Cluster.StartAsync(2, fanout: 2, rootFanout: 2);
        var options = new ScreenOptions { Camera = camera, X11Display = null, Fps = 24, Kbps = 1200, KeyFrameSeconds = 1, MaxWidth = 1280, MaxHeight = 720, BlurBackground = true };
        using var sharer = ScreenSharer.StartCamera(cluster.Root, cluster.Rooms[0], "Test camera", options);
        Assert.True(sharer.BlurBackground);
        try
        {
            await TestUtil.WaitFor(() => sharer.Frames >= 24, 30_000);
            sharer.BlurBackground = false;
            long at = sharer.Frames;
            await TestUtil.WaitFor(() => sharer.Frames >= at + 12, 15_000);
            sharer.BlurBackground = true;
            at = sharer.Frames;
            await TestUtil.WaitFor(() => sharer.Frames >= at + 12, 15_000);
        }
        catch (TimeoutException) { output.WriteLine(sharer.Describe()); throw; }
        Assert.True(sharer.BlurBackground);
    }
}
