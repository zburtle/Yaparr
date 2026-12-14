using Yaparr.Screen;
using TestWindow = Yaparr.Tests.InProcessWindowTests.TestWindow;

namespace Yaparr.Tests;

/// <summary>
/// What a viewer is shown is what was on the screen: a window of known colours is captured for real, encoded by each graphics card and codec this
/// computer has (and by VP8 in software), decoded again and looked at. Like the other capture tests these need Windows, FFmpeg's libraries and a
/// desktop to open a window on, and a card's cases do nothing where that card cannot do the codec; the output says which ran. The build server has
/// neither, so run them on a computer that does: <c>dotnet test tests/Yaparr.Tests --filter "FullyQualifiedName~CapturedPictureTests|FullyQualifiedName~InProcess" --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class CapturedPictureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    public static TheoryData<ScreenCodec, HardwareEncoder?, bool> Encoders()
    {
        var cases = new TheoryData<ScreenCodec, HardwareEncoder?, bool> { { ScreenCodec.Vp8, null, false } };
        foreach (var codec in new[] { ScreenCodec.H264, ScreenCodec.H265, ScreenCodec.Av1 })
            foreach (var card in new[] { HardwareEncoder.Nvenc, HardwareEncoder.Amf, HardwareEncoder.Qsv })
            {
                cases.Add(codec, card, false);
                if (card != HardwareEncoder.Qsv) cases.Add(codec, card, true);   // pictures kept on the card
            }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Encoders))]
    public async Task A_captured_window_reaches_a_viewer_with_its_own_colours(ScreenCodec codec, HardwareEncoder? card, bool onCard)
    {
        if (!Ready() || !CanEncode(codec, card)) return;
        using var window = new TestWindow(120, 120, 800, 500, halves: true);
        if (window.Handle == IntPtr.Zero) return;
        await Task.Delay(500);

        var picture = await CaptureAsync(Options(codec, card, onCard, window.Handle.ToInt64()), codec, card);

        AssertRed(picture.At(0.25, 0.5));
        AssertBlue(picture.At(0.75, 0.5));
    }

    [Fact]
    public async Task A_window_behind_another_is_captured_as_itself()
    {
        if (!Ready() || !CanEncode(ScreenCodec.Vp8, null)) return;
        using var window = new TestWindow(120, 120, 800, 500, halves: true);
        using var cover = new TestWindow(100, 100, 900, 600, onTop: true);
        if (window.Handle == IntPtr.Zero || cover.Handle == IntPtr.Zero) return;
        await Task.Delay(500);

        var picture = await CaptureAsync(Options(ScreenCodec.Vp8, null, false, window.Handle.ToInt64()), ScreenCodec.Vp8, null);

        AssertRed(picture.At(0.25, 0.5));
        AssertBlue(picture.At(0.75, 0.5));
    }

    [Fact]
    public async Task A_captured_monitor_shows_the_window_that_is_on_it()
    {
        if (!Ready() || !CanEncode(ScreenCodec.Vp8, null)) return;
        if (Displays.List().FirstOrDefault(d => d.Primary) is not { } display) return;
        using var window = new TestWindow(120, 120, 800, 500, halves: true, onTop: true);
        if (window.Handle == IntPtr.Zero) return;
        await Task.Delay(500);

        var picture = await CaptureAsync(Options(ScreenCodec.Vp8, null, false, display: display), ScreenCodec.Vp8, null);

        // Where the window lands depends on the monitor and its scaling; that both its colours are there in quantity does not.
        double red = picture.Share(IsRed), blue = picture.Share(IsBlue);
        output.WriteLine($"{red:P1} of the monitor is the window's red, {blue:P1} its blue");
        Assert.True(red > 0.01 && blue > 0.01, $"red {red:P1}, blue {blue:P1}");
    }

    private bool Ready()
    {
        if (OperatingSystem.IsWindows() && FfmpegLibraries.IsAvailable) return true;
        output.WriteLine("not run: needs Windows and FFmpeg's libraries");
        return false;
    }

    private bool CanEncode(ScreenCodec codec, HardwareEncoder? card)
    {
        if (!InProcessDecoder.IsAvailable(codec)) { output.WriteLine($"not run: no {codec} decoder"); return false; }
        if (card is not { } hardware) return true;
        if (InProcessEncoder.Probe(codec, hardware, out var why)) return true;
        output.WriteLine($"not run: {codec} on {hardware}: {why}");
        return false;
    }

    private static ScreenOptions Options(ScreenCodec codec, HardwareEncoder? card, bool onCard, long? window = null, Display? display = null) => new()
    {
        WindowHandle = window, Display = display, X11Display = null, Fps = 30, Kbps = 4000, KeyFrameSeconds = 1, MaxWidth = 1280, MaxHeight = 720,
        Codec = codec, Encoder = card, CaptureOnCard = onCard, InProcessAsked = true,
    };

    private sealed record Picture(byte[] Nv12, int Width, int Height)
    {
        public (byte Y, byte U, byte V) At(int x, int y)
        {
            int chroma = Width * Height + y / 2 * Width + x / 2 * 2;
            return (Nv12[y * Width + x], Nv12[chroma], Nv12[chroma + 1]);
        }

        public (byte Y, byte U, byte V) At(double across, double down) => At((int)(across * Width), (int)(down * Height));

        public double Share(Func<(byte Y, byte U, byte V), bool> matches)
        {
            int hits = 0, looked = 0;
            for (int y = 0; y < Height; y += 4)
                for (int x = 0; x < Width; x += 4, looked++)
                    if (matches(At(x, y))) hits++;
            return (double)hits / looked;
        }
    }

    // Loose on purpose: whichever colour matrix and however the encoder rounds, red is high in V and blue high in U.
    private static bool IsRed((byte Y, byte U, byte V) p) => p.V > 200 && p.U < 120;
    private static bool IsBlue((byte Y, byte U, byte V) p) => p.U > 200 && p.V < 140;
    private static void AssertRed((byte Y, byte U, byte V) p) => Assert.True(IsRed(p), $"not red: Y {p.Y}, U {p.U}, V {p.V}");
    private static void AssertBlue((byte Y, byte U, byte V) p) => Assert.True(IsBlue(p), $"not blue: Y {p.Y}, U {p.U}, V {p.V}");

    // Shares for real and decodes what would be sent, from the first key frame on; the last picture is the one looked at.
    private async Task<Picture> CaptureAsync(ScreenOptions options, ScreenCodec codec, HardwareEncoder? card)
    {
        using var cluster = await MediaTreeTests.Cluster.StartAsync(2, fanout: 2, rootFanout: 2);
        using var sharer = ScreenSharer.Start(cluster.Root, cluster.Rooms[0], "Test picture", options);
        var sent = new List<byte[]>();
        sharer.FrameEncoded += (frame, key) =>
        {
            lock (sent)
                if ((key || sent.Count > 0) && sent.Count < 60) sent.Add(frame.ToArray());
        };
        try { await TestUtil.WaitFor(() => { lock (sent) return sent.Count >= 15; }, 30_000); }
        catch (TimeoutException) { output.WriteLine(sharer.Describe()); throw; }
        Assert.Equal(codec, sharer.Codec);   // and not something it fell back to
        Assert.Equal(card, sharer.Encoder);
        output.WriteLine($"ran: {sharer.EncoderDetails}; fallback: {sharer.FallbackReason ?? "none"}");

        using var decoder = new InProcessDecoder(codec);
        Picture? picture = null;
        byte[][] frames;
        lock (sent) frames = sent.ToArray();
        foreach (var frame in frames) decoder.Decode(frame, 0, 0, (nv12, w, h) => picture = new Picture(nv12.ToArray(), w, h));
        Assert.True(picture != null, "nothing decoded: " + decoder.LastError);
        return picture!;
    }
}
