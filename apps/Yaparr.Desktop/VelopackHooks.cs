using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Velopack;

namespace Yaparr.Desktop;

// What a copy installed by Velopack does when Velopack starts it to finish an install or update, or before an uninstall: what the MSI's own tables
// did for it. These run in a few seconds at most and show nothing (Velopack gives them 15 to 30 seconds and then ends them).
[SupportedOSPlatform("windows")]
internal static class VelopackHooks
{
    private const string LinkKey = @"Software\Classes\yaparr";

    /// <summary>Hands the start to Velopack, which runs the step it started the app for (and then ends the process), or returns at once.</summary>
    public static void Run() =>
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => RegisterLinks())
            .OnAfterUpdateFastCallback(_ => RegisterLinks())
            .OnBeforeUninstallFastCallback(_ => UnregisterLinks())
            .Run();

    /// <summary>
    /// The program yaparr:// links start: Velopack's launcher in the install folder, which starts whatever version is current, if it is there;
    /// otherwise the app in <c>current</c>, whose path also stays the same across updates.
    /// </summary>
    internal static string LinkTarget(string root, string appInCurrent)
    {
        var launcher = Path.Combine(root, Path.GetFileName(appInCurrent));
        return File.Exists(launcher) ? launcher : appInCurrent;
    }

    /// <summary>yaparr:// links (shared as https://yaparr.com/join#... pages) open in this app, as the MSI registered them.</summary>
    public static void RegisterLinks()
    {
        if (Updater.VelopackRoot is not { } root || Environment.ProcessPath is not { } exe) return;
        var target = LinkTarget(root, exe);
        using var key = Registry.CurrentUser.CreateSubKey(LinkKey);
        key.SetValue("", "URL:Yaparr");
        key.SetValue("URL Protocol", "");
        using (var icon = key.CreateSubKey("DefaultIcon")) icon.SetValue("", $"{target},0");
        using (var command = key.CreateSubKey(@"shell\open\command")) command.SetValue("", $"\"{target}\" \"%1\"");
    }

    /// <summary>Takes the links away again, but only if they still start this install: a copy installed some other way may have them now.</summary>
    public static void UnregisterLinks()
    {
        if (Updater.VelopackRoot is not { } root) return;
        string? command;
        using (var key = Registry.CurrentUser.OpenSubKey(LinkKey + @"\shell\open\command")) command = key?.GetValue("") as string;
        if (command == null || !StartsInside(command, root)) return;
        Registry.CurrentUser.DeleteSubKeyTree(LinkKey, throwOnMissingSubKey: false);
    }

    internal static bool StartsInside(string command, string root)
    {
        var program = command.TrimStart().StartsWith('"') ? command.TrimStart()[1..].Split('"')[0] : command.Split(' ')[0];
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(program).StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }
}
