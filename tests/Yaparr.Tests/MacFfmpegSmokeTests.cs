using FFmpeg.AutoGen;
using Yaparr.Screen;

namespace Yaparr.Tests;

// Does the macOS FFmpeg build (Yaparr.FFmpeg release) load and work on a Mac? It runs only on macOS and only when YAPARR_MAC_SMOKE=1 is set (the macOS CI job
// sets it), because it downloads the build. Nobody is at the screen on the runner, so this cannot test the Screen Recording permission or what a capture
// looks like; it tests that the libraries load, encode, and know the Mac's capture device.
[Trait(TestTraits.Category, TestTraits.Integration)]
public unsafe class MacFfmpegSmokeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static bool Enabled => OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("YAPARR_MAC_SMOKE") == "1";

    private bool Load()
    {
        var package = FfmpegPackage.ForThisSystem;
        Assert.NotNull(package);
        var folder = Path.Combine(Path.GetTempPath(), "yaparr-mac-smoke-" + Guid.NewGuid().ToString("N"));
        string installed = FfmpegInstaller.InstallAsync(package!, directory: folder).GetAwaiter().GetResult();
        output.WriteLine("installed in " + installed);
        Environment.SetEnvironmentVariable("YAPARR_FFMPEG_LIBS", installed);
        FfmpegLibraries.LookAgain();
        bool ok = FfmpegLibraries.TryLoad(out var why);
        output.WriteLine(ok ? FfmpegLibraries.Describe() : why);
        return ok;
    }

    [Fact]
    public void The_libraries_load_and_have_the_encoders_and_decoders_yaparr_uses()
    {
        if (!Enabled) return;
        Assert.True(Load());
        Assert.Contains("libvpx", FfmpegLibraries.Encoders());
        Assert.Contains("h264", FfmpegLibraries.Decoders());
        Assert.Contains("vp8", FfmpegLibraries.Decoders());
        Assert.Contains("libdav1d", FfmpegLibraries.Decoders());
    }

    [Fact]
    public void Software_vp8_encodes_pictures()
    {
        if (!Enabled) return;
        Assert.True(Load());
        const int w = 320, h = 240;
        var options = new ScreenOptions { Fps = 10, Kbps = 500, Codec = ScreenCodec.Vp8 };
        using var encoder = new InProcessEncoder(w, h, options, null, ScreenCodec.Vp8, null);
        var picture = new byte[encoder.PictureBytes];
        int packets = 0;
        bool key = false;
        for (int i = 0; i < 20; i++)
        {
            for (int j = 0; j < picture.Length; j++) picture[j] = (byte)((j + i * 7) & 0xFF);
            encoder.Encode(picture, i == 0, (data, isKey) => { packets++; key |= isKey; Assert.NotEmpty(data); });
        }
        output.WriteLine($"{packets} packets");
        Assert.True(packets > 0);
        Assert.True(key);
    }

    [Theory]
    [InlineData("h264_videotoolbox")]
    [InlineData("hevc_videotoolbox")]
    public void The_videotoolbox_encoders_exist_and_encode(string name)
    {
        if (!Enabled) return;
        Assert.True(Load());
        var codec = ffmpeg.avcodec_find_encoder_by_name(name);
        Assert.True(codec != null, "no " + name);
        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        var frame = ffmpeg.av_frame_alloc();
        var packet = ffmpeg.av_packet_alloc();
        try
        {
            const int w = 640, h = 360;
            ctx->width = w; ctx->height = h;
            ctx->time_base = new AVRational { num = 1, den = 30 };
            ctx->framerate = new AVRational { num = 30, den = 1 };
            ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            ctx->bit_rate = 1_000_000;
            ctx->gop_size = 30;
            ctx->max_b_frames = 0;
            int opened = ffmpeg.avcodec_open2(ctx, codec, null);
            output.WriteLine($"{name}: avcodec_open2 = {opened}");
            // No hardware encoder on a runner that is a virtual machine is a result to report, not a failure of the build.
            if (opened < 0) { output.WriteLine("the runner has no hardware encoder; found but not opened"); return; }
            frame->format = (int)AVPixelFormat.AV_PIX_FMT_NV12; frame->width = w; frame->height = h;
            Assert.Equal(0, ffmpeg.av_frame_get_buffer(frame, 0));
            int packets = 0;
            for (int i = 0; i < 30; i++)
            {
                Assert.Equal(0, ffmpeg.av_frame_make_writable(frame));
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) frame->data[0][y * frame->linesize[0] + x] = (byte)(x + y + i * 3);
                for (int y = 0; y < h / 2; y++) for (int x = 0; x < w; x++) frame->data[1][y * frame->linesize[1] + x] = 128;
                frame->pts = i;
                Assert.True(ffmpeg.avcodec_send_frame(ctx, frame) >= 0);
                while (ffmpeg.avcodec_receive_packet(ctx, packet) == 0) { packets++; ffmpeg.av_packet_unref(packet); }
            }
            ffmpeg.avcodec_send_frame(ctx, null);
            while (ffmpeg.avcodec_receive_packet(ctx, packet) == 0) { packets++; ffmpeg.av_packet_unref(packet); }
            output.WriteLine($"{name}: {packets} packets");
            Assert.True(packets > 0);
        }
        finally
        {
            var f = frame; ffmpeg.av_frame_free(&f);
            var p = packet; ffmpeg.av_packet_free(&p);
            var c = ctx; ffmpeg.avcodec_free_context(&c);
        }
    }

    [Fact]
    public void The_avfoundation_capture_device_is_there()
    {
        if (!Enabled) return;
        Assert.True(Load());
        ffmpeg.avdevice_register_all();
        var format = ffmpeg.av_find_input_format("avfoundation");
        Assert.True(format != null, "no avfoundation input device");
        // Listing the devices may be refused without the camera and screen permissions; what it says is worth having in the log.
        AVDeviceInfoList* list = null;
        int result = ffmpeg.avdevice_list_input_sources(format, null, null, &list);
        output.WriteLine($"avdevice_list_input_sources = {result}, devices {(list == null ? 0 : list->nb_devices)}");
        if (list != null)
        {
            for (int i = 0; i < list->nb_devices; i++)
                output.WriteLine("  " + System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)list->devices[i]->device_description));
            ffmpeg.avdevice_free_list_devices(&list);
        }
    }
}
