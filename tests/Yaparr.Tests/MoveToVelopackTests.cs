using System.Diagnostics;
using System.Security.Cryptography;
using Yaparr.Desktop;
using Yaparr.Updates;

namespace Yaparr.Tests;

// A copy installed from the MSI updates by running Velopack's installer, which moves it to Velopack. The script that does it once the app has closed
// is run here with stand-ins: an "installer" that records how it was run and ends with a given code, and an "old app" that records being started again.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class MoveToVelopackTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-move-" + Guid.NewGuid().ToString("N"));

    // What the script wrote about itself (move-runner.log) and what PowerShell printed, for the message of a test that fails.
    private string _said = "";

    public MoveToVelopackTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Only_the_x64_installer_of_a_release_is_taken_as_Velopack_s()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(Updater.IsVelopackSetup("Yaparr-1.130.0-x64-setup.exe"));
        Assert.False(Updater.IsVelopackSetup("Yaparr-1.130.0-x64.msi"));
        Assert.False(Updater.IsVelopackSetup("Yaparr.Desktop-win-Setup.exe"));
        Assert.False(Updater.IsVelopackSetup("Yaparr-1.130.0-arm64-setup.exe"));
        Assert.False(Updater.IsVelopackSetup("Yaparr.Desktop-1.130.0-full.nupkg"));
    }

    private (string? Setup, string? OldApp) RunMove(int setupExit, bool rightChecksum = true)
    {
        var setupRecord = Path.Combine(_dir, "setup-ran.txt");
        var appRecord = Path.Combine(_dir, "app-started.txt");
        var setup = Path.Combine(_dir, "Yaparr-9.9.9-x64-setup.cmd");
        File.WriteAllText(setup, $"@echo off\r\n(echo args=%*)> \"{setupRecord}\"\r\nexit /b {setupExit}\r\n");
        var app = Path.Combine(_dir, "old app.cmd");
        File.WriteAllText(app, $"@echo off\r\n(echo restarted=%YAPARR_RESTARTED% failed=%YAPARR_UPDATE_FAILED%)> \"{appRecord}\"\r\n");
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(setup)));
        if (!rightChecksum) sha = new string('0', 64);
        var script = Path.Combine(_dir, "move-runner.ps1");
        File.WriteAllText(script, UpdateVerifier.WindowsMoveRunnerScript);

        var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-WaitFor", "2147483646", "-Setup", setup,
                                    "-Sha256", sha, "-App", app, "-NewRoot", Path.Combine(_dir, "new"), "-NewCopySeconds", "1" })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        process.WaitForExit(60_000);
        // The old app is started detached: give it a moment to write.
        for (int i = 0; i < 30 && !File.Exists(appRecord); i++) Thread.Sleep(100);
        Thread.Sleep(200);
        var log = Path.Combine(_dir, "move-runner.log");
        _said = $"script log:\n{(File.Exists(log) ? File.ReadAllText(log) : "(none)")}\nout: {output.Result}\nerrors: {errors.Result}";
        return (File.Exists(setupRecord) ? File.ReadAllText(setupRecord).Trim() : null, File.Exists(appRecord) ? File.ReadAllText(appRecord).Trim() : null);
    }

    [Fact]
    public void When_the_installer_succeeds_it_ran_quietly_and_the_old_copy_is_not_started_again()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (setup, oldApp) = RunMove(setupExit: 0);
        Assert.True(setup == "args=--silent", $"the installer ran as: {setup ?? "(not at all)"}\n{_said}");
        Assert.True(oldApp == null, $"the old copy was started again\n{_said}");
    }

    [Fact]
    public void When_the_installer_fails_the_old_copy_starts_again_and_hears_that_the_update_did_not_install()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (setup, oldApp) = RunMove(setupExit: 1);
        Assert.True(setup != null, $"the installer did not run\n{_said}");
        Assert.True(oldApp == "restarted=1 failed=1", $"the old copy: {oldApp ?? "(not started)"}\n{_said}");
    }

    [Fact]
    public void An_installer_changed_after_it_was_checked_is_not_run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (setup, oldApp) = RunMove(setupExit: 0, rightChecksum: false);
        Assert.Null(setup);
        Assert.Equal("restarted=1 failed=1", oldApp);
    }

    [Fact]
    public void The_script_has_the_line_endings_PowerShell_wants()
    {
        Assert.DoesNotContain("\n", UpdateVerifier.WindowsMoveRunnerScript.Replace("\r\n", ""));
    }

    [Fact]
    public void Looking_for_the_MSI_install_finds_nothing_when_there_is_none_and_does_not_throw()
    {
        if (!OperatingSystem.IsWindows()) return;
        // This machine may have Yaparr's MSI installed; either way the answer is a list of product codes.
        Assert.All(MsiRemoval.InstalledProducts(), code => Assert.Matches("^\\{[0-9A-F-]{36}\\}$", code));
    }
}
