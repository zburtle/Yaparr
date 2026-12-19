using Yaparr.Screen;

namespace Yaparr.Tests;

// The runner has no one to allow the Screen Recording permission, so a capture is either refused with the sentence that says how to allow it, or it works
// (a runner that has the permission). What it did is in the log. Runs only on macOS with YAPARR_MAC_SMOKE=1, like MacFfmpegSmokeTests.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class MacScreenSmokeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static bool Enabled => OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("YAPARR_MAC_SMOKE") == "1";

    [Fact]
    public async Task A_screen_capture_starts_or_says_that_the_permission_is_missing()
    {
        if (!Enabled) return;
        var package = FfmpegPackage.ForThisSystem;
        Assert.NotNull(package);
        var folder = Path.Combine(Path.GetTempPath(), "yaparr-mac-screen-" + Guid.NewGuid().ToString("N"));
        string installed = await FfmpegInstaller.InstallAsync(package!, directory: folder);
        Environment.SetEnvironmentVariable("YAPARR_FFMPEG_LIBS", installed);
        FfmpegLibraries.LookAgain();
        Assert.True(FfmpegLibraries.TryLoad(out var why), why);
        var screens = Displays.List();
        output.WriteLine($"screens: {string.Join(", ", screens.Select(d => $"{d.Name} {d.Width}x{d.Height} at {d.X},{d.Y}{(d.Primary ? " (main)" : "")}"))}");
        Assert.NotEmpty(screens);
        try
        {
            using var capture = new InProcessCapture(new ScreenOptions { Fps = 10, Display = screens[0], MaxWidth = 1280, MaxHeight = 720 });
            await capture.WaitForFirstAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            output.WriteLine($"capture works: {capture.Width}x{capture.Height}");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Screen Recording"))
        {
            output.WriteLine("permission missing, as expected on a runner: " + ex.Message);
        }
    }

    [Fact]
    public async Task A_window_is_listed_and_a_picture_of_it_is_taken()
    {
        if (!Enabled) return;
        var folder = Path.Combine(Path.GetTempPath(), "yaparr-mac-window-" + Guid.NewGuid().ToString("N"));
        string installed = await FfmpegInstaller.InstallAsync(FfmpegPackage.ForThisSystem!, directory: folder);
        Environment.SetEnvironmentVariable("YAPARR_FFMPEG_LIBS", installed);
        FfmpegLibraries.LookAgain();
        Assert.True(FfmpegLibraries.TryLoad(out var why), why);
        // A window of our own to look at: Calculator, which has a window as soon as it starts and is closed again below.
        using (var open = System.Diagnostics.Process.Start("/usr/bin/open", ["-a", "Calculator"])) await open!.WaitForExitAsync();
        try
        {
            await Task.Delay(4000);
            var windows = ShareWindows.List(Environment.ProcessId);
            output.WriteLine($"windows: {windows.Count}: {string.Join("; ", windows.Select(w => w.Label))}");
            var calculator = windows.FirstOrDefault(w => w.Program.Contains("Calculator", StringComparison.OrdinalIgnoreCase));
            if (calculator == null) { output.WriteLine("no Calculator window was listed (titles need the Screen Recording permission)"); return; }
            Assert.True(ShareWindows.Exists(calculator.Handle));
            using var capture = new InProcessCapture(new ScreenOptions { Fps = 10, WindowHandle = calculator.Handle, MaxWidth = 1280, MaxHeight = 720 });
            await capture.WaitForFirstAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            output.WriteLine($"window capture works: {capture.Width}x{capture.Height}");
        }
        finally
        {
            using var quit = System.Diagnostics.Process.Start("/usr/bin/osascript", ["-e", "tell application \"Calculator\" to quit"]);
            await quit!.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task The_sound_of_the_other_programs_is_tapped_or_the_permission_is_said_to_be_missing()
    {
        if (!Enabled || !OperatingSystem.IsMacOS()) return;
        if (!MacProcessTap.IsSupported) { output.WriteLine("this macOS is older than 14.2: no sound sharing"); return; }
        long values = 0;
        try
        {
            using var tap = MacProcessTap.Start(Environment.ProcessId, exclude: true, (_, count) => Interlocked.Add(ref values, count));
            // Something to hear: the system's own voice, spoken for a moment.
            using (var say = System.Diagnostics.Process.Start("/usr/bin/say", ["Yaparr"])) await say!.WaitForExitAsync();
            await Task.Delay(1000);
            output.WriteLine($"sound tap works: {Interlocked.Read(ref values)} values came");
        }
        catch (InvalidOperationException ex)
        {
            output.WriteLine("sound tap could not start, as may happen on a runner: " + ex.Message);
        }
    }

    [Fact]
    public async Task A_mac_can_decode_on_VideoToolbox_or_says_why_not()
    {
        if (!Enabled || !OperatingSystem.IsMacOS()) return;
        var folder = Path.Combine(Path.GetTempPath(), "yaparr-mac-decode-" + Guid.NewGuid().ToString("N"));
        string installed = await FfmpegInstaller.InstallAsync(FfmpegPackage.ForThisSystem!, directory: folder);
        Environment.SetEnvironmentVariable("YAPARR_FFMPEG_LIBS", installed);
        FfmpegLibraries.LookAgain();
        Assert.True(FfmpegLibraries.TryLoad(out var why), why);
        try
        {
            using var decoder = new InProcessDecoder(ScreenCodec.H264, DecodeDevice.VideoToolbox);
            output.WriteLine("decoder: " + decoder.Description);
        }
        catch (PlatformNotSupportedException ex) { output.WriteLine("VideoToolbox decoder could not be opened: " + ex.Message); }
    }
}
