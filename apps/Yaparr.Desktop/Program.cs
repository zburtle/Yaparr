using Avalonia;

namespace Yaparr.Desktop;

internal static class Program
{
    /// <summary>The link this copy was started with (the operating system opened a yaparr:// link and no copy was running), if any.</summary>
    public static DeepLink? StartupLink { get; private set; }

    /// <summary>Set by a copy that starts its successor, which then does not hand over to it.</summary>
    public const string RestartVariable = "YAPARR_RESTARTED";

    /// <summary>Set for the copy started after an update that could not be installed (on Linux the update is installed once the app has closed, and the app starts again either way).</summary>
    public const string UpdateFailedVariable = "YAPARR_UPDATE_FAILED";

    /// <summary>True when this copy was started after an update that was not installed.</summary>
    public static bool UpdateFailed { get; private set; }

    /// <summary>
    /// True when this copy was installed by Velopack's installer on Windows: the app is in <c>current</c> and Velopack's <c>Update.exe</c> is in
    /// the folder above (docs/installer-and-updates.md). False for a copy installed from the MSI and for one run from a build.
    /// </summary>
    public static bool IsVelopackInstall { get; } = OperatingSystem.IsWindows() && IsVelopackLayout(AppContext.BaseDirectory);

    internal static bool IsVelopackLayout(string appDirectory)
    {
        var dir = new DirectoryInfo(Path.TrimEndingDirectorySeparator(appDirectory));
        return dir.Name.Equals("current", StringComparison.OrdinalIgnoreCase) && dir.Parent is { } root && File.Exists(Path.Combine(root.FullName, "Update.exe"));
    }

    /// <summary>What happened at start before the log was open; written to it once it is.</summary>
    public static List<string> StartupNotes { get; } = [];

    // Held until the process ends.
    private static ProfileLock? _profileLock;

    /// <summary>Lets go of the lock on the data folder, which stays inside it and so keeps it from being moved.</summary>
    internal static void ReleaseProfileLock() { _profileLock?.Dispose(); _profileLock = null; }

    [STAThread]
    public static void Main(string[] args)
    {
        // First of all, as Velopack asks: when its installer or updater starts the app to run a step of an install, update or uninstall, this does
        // that step and ends the process. Only in a copy Velopack installed: elsewhere it would do nothing but write a log of its own to
        // %LocalAppData%\velopack on every start. Not on Linux, where the .deb and the Flatpak are updated by their own package managers.
        if (IsVelopackInstall && OperatingSystem.IsWindows())
        {
            VelopackHooks.Run();
            // A copy moved over from the MSI: the old install goes now that this one runs (MsiRemoval says why before there is a window).
            MsiRemoval.RemoveIfInstalled(StartupNotes.Add);
        }
        CrashLog.Install();
        // A copy that is already running (possibly hidden in the notification area) takes the link, or is just brought to the front, and this one has
        // nothing more to do. A copy started by the other one's restart does not look: the old one is still closing.
        var link = DeepLink.FromArgs(args);
        var restarted = Environment.GetEnvironmentVariable(RestartVariable) == "1";
        Environment.SetEnvironmentVariable(RestartVariable, null);
        UpdateFailed = Environment.GetEnvironmentVariable(UpdateFailedVariable) == "1";
        Environment.SetEnvironmentVariable(UpdateFailedVariable, null);
        var dataIndex = Array.IndexOf(args, "--data");
        var data = dataIndex >= 0 && dataIndex + 1 < args.Length ? args[dataIndex + 1] : AppData.DefaultDirectory;
        if (!restarted)
        {
            // The running copy is told which version this one is: if it is older (an update was installed while it ran), it offers to restart.
            var version = LinkChannel.VersionPrefix + Updater.CurrentVersion.ToString(3);
            if (LinkChannel.TrySend(LinkChannel.NameFor(data), link?.ToAppUri() ?? LinkChannel.ShowLine, link != null ? 1000 : 250, version)) return;
        }
        // No copy answered. Two copies of one profile would be two members with the same identity, so if another copy holds the profile (it may
        // still be starting or waiting at the app lock) this one ends at once. A copy started by the other one's restart waits for it to close.
        var heldByAnother = false;
        _profileLock = restarted ? ProfileLock.Wait(data, 15_000) : ProfileLock.TryTake(data, out heldByAnother);
        if (!restarted && _profileLock == null && heldByAnother) return;
        StartupLink = link;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
        // On a Wayland desktop, speak Wayland ourselves rather than go through XWayland; X11 where there is no Wayland to speak to. YAPARR_X11=1 keeps to
        // X11, for a desktop where the window misbehaves. The application id is what ties the window to the .desktop file, and so to its icon.
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("YAPARR_X11") != "1")
            builder = builder.With(new WaylandPlatformOptions { AppId = LinuxDesktop.DesktopId[..^".desktop".Length] }).UseWaylandWithFallback();
        return builder;
    }
}
