using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Yaparr.Updates;

namespace Yaparr.Desktop;

/// <param name="FeedUrl">For a Velopack install: where the release's <c>releases.win.json</c> is, which Velopack reads the package's details from.</param>
/// <param name="FeedSha256">Its checksum from the signed manifest.</param>
public sealed record UpdateInfo(Version Version, string Tag, string Notes, string Name, string DownloadUrl, string? Sha256, long Size = 0, int? SecurityLevel = null,
    string? FeedUrl = null, string? FeedSha256 = null);

public static partial class Updater
{
    private static readonly HttpClient Http = CreateClient();

    /// <summary>Where the steps of an update are written (the log), so a failed update can be understood afterwards.</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>Windows ships an MSI, Debian/Ubuntu a .deb and a Mac a zipped app; on other systems there is no installer to update from.</summary>
    public static string? Repository => InstallerExtension is null || IsFlatpak ? null : ProjectRepository;

    // The repository this build's releases are in, whether or not it can install them itself.
    private static string? ProjectRepository
    {
        get
        {
            var repo = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "UpdateRepository")?.Value;
            return string.IsNullOrWhiteSpace(repo) ? null : repo;
        }
    }

    /// <summary>The security level of the latest release, from its signed manifest; null when it cannot be told.</summary>
    public static async Task<int?> LatestSecurityLevelAsync(CancellationToken ct = default) =>
        ProjectRepository is { } repo ? await SecurityUpdates.LatestAsync(Http, repo, ct) : null;

    /// <summary>The link that opens an issue form of the project's repository with some of its fields filled in (the form's field ids as the names).</summary>
    public static string IssueFormUrl(string template, string version, string system) =>
        $"https://github.com/{Repository ?? "zburtle/Yaparr"}/issues/new?template={Uri.EscapeDataString(template)}&version={Uri.EscapeDataString(version)}&system={Uri.EscapeDataString(system)}";

    /// <summary>True when running inside a Flatpak sandbox, which updates the app itself and cannot install a package.</summary>
    public static bool IsFlatpak => OperatingSystem.IsLinux() && File.Exists("/.flatpak-info");

    /// <summary>True when Velopack installed this copy: it updates from the release's Velopack package rather than the MSI (docs/installer-and-updates.md).</summary>
    public static bool IsVelopack => Program.IsVelopackInstall;

    /// <summary>The id the Windows app is packed with (installer/build.ps1).</summary>
    public const string VelopackPackageId = "Yaparr.Desktop";

    /// <summary>Velopack's list of a release's packages, as published with it.</summary>
    public const string VelopackFeedName = "releases.win.json";

    private static string? InstallerExtension =>
        OperatingSystem.IsWindows() ? (IsVelopack ? "-full.nupkg" : ".msi") : OperatingSystem.IsLinux() ? ".deb" : MacBundle != null ? ".zip" : null;

    /// <summary>
    /// True for Velopack's installer of a release (installer/build.ps1). A copy installed from the MSI updates by running it, which moves it to
    /// Velopack (<see cref="UpdateVerifier.WindowsMoveRunnerScript"/>); a release without a signed one still updates it from the MSI.
    /// </summary>
    public static bool IsVelopackSetup(string name) =>
        OperatingSystem.IsWindows() && !IsVelopack && name.StartsWith("Yaparr-", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-x64-setup.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Yaparr.app this copy runs from on a Mac; null elsewhere, and for a copy that is not in an app (one started from the build folder, which has nothing to replace).</summary>
    public static string? MacBundle => OperatingSystem.IsMacOS() ? MacBundleOf(AppContext.BaseDirectory) : null;

    internal static string? MacBundleOf(string baseDirectory)
    {
        var dir = Path.TrimEndingDirectorySeparator(baseDirectory);
        if (!dir.EndsWith(".app/Contents/MacOS", StringComparison.Ordinal)) return null;
        return dir[..^"/Contents/MacOS".Length];
    }

    /// <summary>What the tags of this system's releases start with (<c>v</c> on Windows, <c>linux-v</c>, <c>macos-v</c>).</summary>
    public static string TagPrefix => DesktopReleases.PrefixForThisSystem;

    private static string MacArchitecture => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    /// <summary>Debian architecture name of this process, as used in the .deb file name.</summary>
    private static string DebArchitecture => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";

    /// <summary>True if a release asset is the installer for this system.</summary>
    public static bool IsInstaller(string name)
    {
        if (InstallerExtension is not { } ext || !name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return false;
        if (IsVelopack) return name.StartsWith(VelopackPackageId + "-", StringComparison.OrdinalIgnoreCase);
        if (ext == ".zip") return name.StartsWith("Yaparr-", StringComparison.OrdinalIgnoreCase) && name.EndsWith($"-macos-{MacArchitecture}.zip", StringComparison.OrdinalIgnoreCase);
        return ext != ".deb" || name.EndsWith($"_{DebArchitecture}.deb", StringComparison.OrdinalIgnoreCase);
    }

    public static Version CurrentVersion
    {
        get
        {
            var text = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return TryParse(text, out var v) ? v : new Version(0, 0, 0);
        }
    }

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        var repo = Repository;
        if (repo is null) return null;

        // Each system is released on its own, with its own tags (DesktopReleases), so the list is read and this system's newest release picked.
        using var response = await Http.GetAsync($"https://api.github.com/repos/{repo}/releases?per_page=100", ct);
        if (!response.IsSuccessStatusCode) return null;

        if (DesktopReleases.Newest(await response.Content.ReadAsStringAsync(ct), TagPrefix, CurrentVersion) is not { } root) return null;
        var tag = root.GetProperty("tag_name").GetString();
        if (!TryParse(tag, out var version)) return null;

        var assets = root.GetProperty("assets");
        var signed = await ManifestAsync(assets, repo, ct);
        var level = signed == null ? null : SecurityUpdates.LevelIn(signed, UpdateSignature.ReleaseKey);
        foreach (var asset in OrderedForThisCopy(assets, signed, version))
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!IsInstaller(name) && !IsVelopackSetup(name)) continue;

            // The checksum comes only from the manifest this project signed, never from what GitHub says about the file.
            var sha = signed == null ? null : UpdateSignature.Sha256For(signed, UpdateSignature.ReleaseKey, version.ToString(3), name);

            var url = asset.GetProperty("browser_download_url").GetString()!;
            if (!UpdateVerifier.IsTrustedDownload(url, repo))
            {
                Log?.Invoke($"update: ignored {name}, its address is not one of {repo}'s release downloads");
                continue;
            }
            var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
            Log?.Invoke($"update: {tag} is available ({name}, {(sha == null ? "not signed" : "signed, checksum " + sha[..12] + "...")})");
            long size = asset.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
            if (!IsVelopack) return new UpdateInfo(version, tag!, notes, name, url, sha, size, level);
            // Velopack reads the package's details from the release's list of its packages, which is signed in the manifest too.
            var feed = FindAsset(assets, VelopackFeedName);
            var feedSha = signed == null ? null : UpdateSignature.Sha256For(signed, UpdateSignature.ReleaseKey, version.ToString(3), VelopackFeedName);
            if (feed == null || !UpdateVerifier.IsTrustedDownload(feed, repo))
            {
                Log?.Invoke($"update: {tag} has no {VelopackFeedName} from {repo}, so it cannot be installed here");
                return null;
            }
            return new UpdateInfo(version, tag!, notes, name, url, sha, size, level, feed, feedSha);
        }
        return null;
    }

    // A copy installed from the MSI takes Velopack's installer first, if the manifest signs one; then the MSI.
    private static IEnumerable<JsonElement> OrderedForThisCopy(JsonElement assets, byte[]? signed, Version version)
    {
        var all = assets.EnumerateArray().ToList();
        bool Signed(JsonElement a) => signed != null &&
            UpdateSignature.Sha256For(signed, UpdateSignature.ReleaseKey, version.ToString(3), a.GetProperty("name").GetString() ?? "") != null;
        var setup = all.Where(a => IsVelopackSetup(a.GetProperty("name").GetString() ?? "") && Signed(a));
        return setup.Concat(all.Where(a => !IsVelopackSetup(a.GetProperty("name").GetString() ?? "")));
    }

    private static string? FindAsset(JsonElement assets, string name)
    {
        foreach (var asset in assets.EnumerateArray())
            if (asset.GetProperty("name").GetString() == name) return asset.GetProperty("browser_download_url").GetString();
        return null;
    }

    // The release's signed manifest as published, or null when it has none (or something far too large in its place).
    private static async Task<byte[]?> ManifestAsync(JsonElement assets, string repo, CancellationToken ct)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != UpdateSignature.AssetName) continue;
            var url = asset.GetProperty("browser_download_url").GetString();
            if (!UpdateVerifier.IsTrustedDownload(url, repo)) return null;
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[UpdateSignature.MaxLength + 1];
            var length = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
            return length > UpdateSignature.MaxLength ? null : buffer[..length];
        }
        return null;
    }

    /// <param name="progress">Told how far the download is, from 0 to 1.</param>
    public static async Task<string> DownloadAsync(UpdateInfo update, CancellationToken ct = default, IProgress<double>? progress = null)
    {
        // Nothing is installed that this project did not sign, and only from its own releases.
        if (update.Sha256 is not { } expected)
            throw new InvalidDataException("This update does not carry a valid Yaparr signature, so it was not installed.");
        if (Repository is not { } repo || !UpdateVerifier.IsTrustedDownload(update.DownloadUrl, repo))
            throw new InvalidDataException("The download address is not one of this project's releases.");

        if (IsVelopack && (update.FeedUrl is not { } feedUrl || update.FeedSha256 is not { } feedSha || !UpdateVerifier.IsTrustedDownload(feedUrl, repo)))
            throw new InvalidDataException("This update does not carry a valid Yaparr signature, so it was not installed.");

        // In the user's own folder, closed to other users: the package is installed as root on Linux, and a shared
        // folder such as /tmp would let another user swap it after it was checked.
        var dir = UpdateDirectory;
        AppData.CreatePrivateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir)) { try { File.Delete(old); } catch (IOException) { } }
        if (IsVelopack) await DownloadFileAsync(update.FeedUrl!, VelopackFeedName, update.FeedSha256!, 0, dir, null, ct);
        return await DownloadFileAsync(update.DownloadUrl, update.Name, expected, update.Size, dir, progress, ct);
    }

    private static string UpdateDirectory => Path.Combine(AppData.DefaultDirectory, "update");

    private static async Task<string> DownloadFileAsync(string url, string name, string expected, long size, string dir, IProgress<double>? progress, CancellationToken ct)
    {
        var path = Path.Combine(dir, Path.GetFileName(name));
        // It only gets its real name once it has been checked, so what is called an installer here has always passed.
        var partial = path + ".part";

        try
        {
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(partial);
                long total = response.Content.Headers.ContentLength ?? size, done = 0, reported = 0;
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    // About two hundred reports for the whole file are plenty for a bar.
                    if (progress != null && total > 0 && done - reported >= total / 200) { reported = done; progress.Report(Math.Min(1.0, done / (double)total)); }
                }
                progress?.Report(1.0);
            }
            await UpdateVerifier.VerifyAsync(partial, expected, ct);
            File.Move(partial, path, overwrite: true);
        }
        catch (Exception ex)
        {
            try { File.Delete(partial); } catch (IOException) { }
            if (ex is not OperationCanceledException) Log?.Invoke($"update: could not download {name}: {ex.Message}");
            throw;
        }
        Log?.Invoke($"update: downloaded {name} ({new FileInfo(path).Length / 1024} KB) and its checksum matched");
        return path;
    }

    /// <summary>
    /// Starts the installer. On Windows msiexec replaces the app after this process exits, so the caller should shut
    /// down. On Linux a helper installs the package once the app has closed (asking for the password through the desktop) and starts
    /// the app again, so the caller only shuts down; a copy started after an install that failed is told so (<see cref="Program.UpdateFailed"/>).
    /// </summary>
    public static async Task<bool> InstallAsync(string path, string sha256, CancellationToken ct = default)
    {
        if (OperatingSystem.IsWindows() && IsVelopackSetup(Path.GetFileName(path)))
        {
            await UpdateVerifier.VerifyAsync(path, sha256, ct);
            if (!TryStartMove(path, sha256)) return false;
            Log?.Invoke("update: Velopack's installer runs once Yaparr has closed, and moves Yaparr off the MSI");
            return true;
        }
        if (OperatingSystem.IsWindows())
        {
            // Another program of this user could replace the file between its check and the moment msiexec opens it. So it is checked
            // again through a handle that nobody else can write to or delete through, and that handle stays until msiexec has the
            // package open itself.
            using var locked = await UpdateVerifier.OpenVerifiedAsync(path, sha256, ct);
            Log?.Invoke("update: starting the installer " + path);
            // A quiet install (a progress bar, no pages) run by a small PowerShell script that starts the app again when it is done. If that cannot be
            // started or never opens the package (a policy that blocks scripts), the installer is run the old way, with its pages.
            if (TryStartQuietUpdate(path) && await WaitUntilOpenedByAnotherAsync(path, ct)) return true;
            Log?.Invoke("update: the quiet update did not start, so the installer is run with its pages");
            using var msiexec = Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{path}\"") { UseShellExecute = false });
            await WaitUntilOpenedByAnotherAsync(path, ct);
            return true;
        }

        if (OperatingSystem.IsMacOS())
        {
            // The app is replaced by a helper once it has closed: the files of a running program are not swapped under it. The helper checks the zip again.
            await UpdateVerifier.VerifyAsync(path, sha256, ct);
            var bundle = MacBundle ?? throw new InvalidOperationException("This copy of Yaparr is not in an app that can be replaced.");
            var program = Environment.ProcessPath ?? throw new InvalidOperationException("Could not find the program to start again.");
            var mac = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            foreach (var arg in new[] { "-c", UpdateVerifier.MacUpdateRunnerScript, "yaparr-update", Environment.ProcessId.ToString(), bundle, path, sha256 }) mac.ArgumentList.Add(arg);
            using var helper = Process.Start(mac) ?? throw new InvalidOperationException("Could not start the update.");
            Log?.Invoke("update: Yaparr is replaced once it has closed, and then starts again (" + program + ")");
            return true;
        }

        // apt resolves dependencies and treats this as an upgrade; pkexec shows the usual graphical password prompt. What runs as root copies
        // the package where only root can change it, checks it again there and installs that copy (see UpdateVerifier.LinuxInstallScript).
        // The app has to be closed while the package is installed, or files would be replaced under a running program. So the installer is
        // started by a helper that waits for this process to be gone, installs, and starts the app again; the caller closes the app now.
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Could not find the program to start again.");
        var installer = File.Exists("/usr/bin/pkexec") ? new[] { "pkexec", "/bin/sh" } : new[] { "/bin/sh" };
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var arg in new[] { "-c", UpdateVerifier.LinuxUpdateRunnerScript, "yaparr-update-runner", Environment.ProcessId.ToString(), exe })
            psi.ArgumentList.Add(arg);
        foreach (var arg in installer) psi.ArgumentList.Add(arg);
        foreach (var arg in new[] { "-c", UpdateVerifier.LinuxInstallScript, "yaparr-update", path, sha256, "/var/tmp" }) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the installer.");
        Log?.Invoke("update: the installer will run once Yaparr has closed, and Yaparr then starts again");
        return true;
    }

    /// <summary>Where Velopack's installer puts the app by default: %LocalAppData%\Yaparr.Desktop (its launcher, and the app in <c>current</c>).</summary>
    public static string VelopackDefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), VelopackPackageId);

    // Starts the script that waits for this copy to close, runs Velopack's installer and makes sure the new copy starts; false if it could not be started.
    [SupportedOSPlatform("windows")]
    private static bool TryStartMove(string setup, string sha256)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return false;
            var script = Path.Combine(Path.GetDirectoryName(setup)!, "move-runner.ps1");
            File.WriteAllText(script, UpdateVerifier.WindowsMoveRunnerScript, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment.Remove("PSModulePath"); // one from PowerShell 7 stops Windows PowerShell finding its own cmdlets
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-WaitFor", Environment.ProcessId.ToString(),
                                        "-Setup", setup, "-Sha256", sha256, "-App", exe, "-NewRoot", VelopackDefaultRoot })
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            Log?.Invoke("update: starting the move to Velopack with " + setup);
            return process != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log?.Invoke("update: could not start the move to Velopack: " + ex.Message);
            return false;
        }
    }

    // Starts the script that installs quietly and starts the app again; false if it could not be started.
    [SupportedOSPlatform("windows")]
    private static bool TryStartQuietUpdate(string package)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return false;
            var dir = Path.GetDirectoryName(package)!;
            var script = Path.Combine(dir, "update-runner.ps1");
            File.WriteAllText(script, UpdateVerifier.WindowsUpdateRunnerScript, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment.Remove("PSModulePath"); // one from PowerShell 7 stops Windows PowerShell finding its own cmdlets
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-App", exe, "-Installer", "msiexec.exe",
                                        "-InstallerArguments", UpdateVerifier.WindowsInstallerArguments(package) })
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            Log?.Invoke("update: starting the quiet update " + package);
            return process != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log?.Invoke("update: could not start the quiet update: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Waits until a program other than this one has the file open, which is msiexec reading the package, so that the lock held
    /// here is not let go before it has its own. Gives up after a time: Windows may not say, and the lock is only a precaution.
    /// Returns whether it was seen.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static async Task<bool> WaitUntilOpenedByAnotherAsync(string path, CancellationToken ct)
    {
        var until = Environment.TickCount64 + 20_000;
        try
        {
            while (Environment.TickCount64 < until)
            {
                if (FileHolders.Others(path).Count > 0) { Log?.Invoke("update: the installer has the package open"); return true; }
                await Task.Delay(100, ct);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            // No Restart Manager: hold on for a short while instead, and take it that the installer started.
            await Task.Delay(3000, ct);
            return true;
        }
        Log?.Invoke("update: the installer was not seen opening the package within 20 seconds");
        return false;
    }

    /// <summary>True if the version that ran last is older than this one: the first start after an update. Not on the very first run.</summary>
    internal static bool WasUpdated(string? lastRun, Version current) => TryParse(lastRun, out var last) && last < current;

    /// <summary>The release's page, with what changed in it.</summary>
    public static string ReleasePage(Version version) => $"https://github.com/{ProjectRepository ?? "zburtle/Yaparr"}/releases/tag/{TagPrefix}{version.ToString(3)}";

    private static bool TryParse(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        foreach (var prefix in new[] { DesktopReleases.LinuxPrefix, DesktopReleases.MacPrefix })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) { text = text[prefix.Length..]; break; }
        text = text.TrimStart('v', 'V');
        var end = text.IndexOfAny(['+', '-']);
        if (end >= 0) text = text[..end];
        if (!Version.TryParse(text, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0));
        return true;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Yaparr-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
