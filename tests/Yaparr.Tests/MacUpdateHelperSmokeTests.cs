using System.Diagnostics;
using System.Security.Cryptography;
using Yaparr.Updates;

namespace Yaparr.Tests;

// Runs the helper that replaces the app after an update, on a Mac, with a small app that is signed ad hoc like the real one. Runs only on macOS with
// YAPARR_MAC_SMOKE=1, like the other Mac smoke tests.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class MacUpdateHelperSmokeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static bool Enabled => OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("YAPARR_MAC_SMOKE") == "1";

    private static async Task<int> Run(string program, params string[] args)
    {
        var psi = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    private static async Task MakeApp(string root, string marker, string text)
    {
        var program = Path.Combine(root, "Yaparr.app", "Contents", "MacOS", "Yaparr.Desktop");
        Directory.CreateDirectory(Path.GetDirectoryName(program)!);
        await File.WriteAllTextAsync(program, $"#!/bin/sh\necho \"{text} failed=$YAPARR_UPDATE_FAILED restarted=$YAPARR_RESTARTED\" > \"{marker}\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllTextAsync(Path.Combine(root, "Yaparr.app", "Contents", "Info.plist"),
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>Yaparr.Desktop</string><key>CFBundleIdentifier</key><string>test.yaparr</string><key>CFBundlePackageType</key><string>APPL</string></dict></plist>");
        Assert.Equal(0, await Run("/usr/bin/codesign", "--force", "--sign", "-", Path.Combine(root, "Yaparr.app")));
    }

    [Fact]
    public async Task The_helper_replaces_the_app_with_the_one_in_the_zip_and_starts_it()
    {
        if (!Enabled) return;
        var dir = Path.Combine(Path.GetTempPath(), "yaparr-mac-update-" + Guid.NewGuid().ToString("N"));
        var oldRoot = Path.Combine(dir, "installed"); var newRoot = Path.Combine(dir, "new");
        var marker = Path.Combine(dir, "marker.txt");
        Directory.CreateDirectory(oldRoot); Directory.CreateDirectory(newRoot);
        await MakeApp(oldRoot, marker, "old");
        await MakeApp(newRoot, marker, "new");
        var zip = Path.Combine(dir, "Yaparr-9.9.9-macos-arm64.zip");
        Assert.Equal(0, await Run("/usr/bin/ditto", "-c", "-k", "--keepParent", Path.Combine(newRoot, "Yaparr.app"), zip));
        var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(zip))).ToLowerInvariant();

        // A process id that is gone, so the helper does not wait.
        int gone = 99999;
        var code = await Run("/bin/sh", "-c", UpdateVerifier.MacUpdateRunnerScript, "yaparr-update", gone.ToString(), Path.Combine(oldRoot, "Yaparr.app"), zip, sha);
        output.WriteLine($"helper exit {code}; marker: {(File.Exists(marker) ? (await File.ReadAllTextAsync(marker)).Trim() : "none")}");
        Assert.Equal(0, code);
        Assert.StartsWith("new", (await File.ReadAllTextAsync(marker)).Trim());
        Assert.Contains("restarted=1", await File.ReadAllTextAsync(marker));
        Assert.DoesNotContain("failed=1", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task A_zip_that_does_not_match_its_checksum_leaves_the_app_as_it_was_and_says_the_update_failed()
    {
        if (!Enabled) return;
        var dir = Path.Combine(Path.GetTempPath(), "yaparr-mac-update-" + Guid.NewGuid().ToString("N"));
        var oldRoot = Path.Combine(dir, "installed"); var newRoot = Path.Combine(dir, "new");
        var marker = Path.Combine(dir, "marker.txt");
        Directory.CreateDirectory(oldRoot); Directory.CreateDirectory(newRoot);
        await MakeApp(oldRoot, marker, "old");
        await MakeApp(newRoot, marker, "new");
        var zip = Path.Combine(dir, "Yaparr-9.9.9-macos-arm64.zip");
        Assert.Equal(0, await Run("/usr/bin/ditto", "-c", "-k", "--keepParent", Path.Combine(newRoot, "Yaparr.app"), zip));

        var code = await Run("/bin/sh", "-c", UpdateVerifier.MacUpdateRunnerScript, "yaparr-update", "99999", Path.Combine(oldRoot, "Yaparr.app"), zip, new string('0', 64));
        output.WriteLine($"helper exit {code}; marker: {(File.Exists(marker) ? (await File.ReadAllTextAsync(marker)).Trim() : "none")}");
        Assert.StartsWith("old", (await File.ReadAllTextAsync(marker)).Trim());
        Assert.Contains("failed=1", await File.ReadAllTextAsync(marker));
    }
}
