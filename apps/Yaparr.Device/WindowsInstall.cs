using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using Yaparr.AppCore;

namespace Yaparr.Device;

/// <summary>
/// Puts the device in as a Windows service: the program under Program Files, the profile under ProgramData where only the service, the system and administrators
/// can read it, run as Local Service, with a firewall rule so that others can reach it.
/// </summary>
internal static class WindowsInstall
{
    public const string ServiceName = "YaparrDevice";
    private const string DisplayName = "Yaparr device", Rule = "Yaparr device";

    private static string Target => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Yaparr Device", "Yaparr.Device.exe");

    [SupportedOSPlatform("windows")]
    public static int Install(string directory, string? code)
    {
        if (!Administrator()) return 1;
        // The released program is one file, which is all that is copied: never whatever else is in the folder it was run from.
        if (Environment.ProcessPath is not { } self || File.Exists(Path.Combine(AppContext.BaseDirectory, "Yaparr.Device.dll")))
        {
            Console.Error.WriteLine("Install from the single-file build of Yaparr.Device (see docs/headless.md).");
            return 1;
        }

        if (Run("sc.exe", quiet: true, "query", ServiceName) == 0) Stop();
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        if (!string.Equals(self, Target, StringComparison.OrdinalIgnoreCase))
        {
            try { OnceFree(() => File.Copy(self, Target, overwrite: true)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not copy the program to {Target}: {ex.Message}");
                return 1;
            }
        }

        // SIDs, so that it works in any language of Windows: SYSTEM and Administrators everything, Local Service may change what is in it, nobody else.
        Directory.CreateDirectory(directory);
        if (Run("icacls.exe", directory, "/setowner", "*S-1-5-32-544", "/T", "/Q") != 0
            || Run("icacls.exe", directory, "/inheritance:r", "/grant:r", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-19:(OI)(CI)M", "/Q") != 0) return 1;
        if (!string.IsNullOrWhiteSpace(code) && !new AppData(directory).HasIdentity)
            File.WriteAllText(Path.Combine(directory, HeadlessDevice.CodeFile), code.Trim());

        var command = $"\"{Target}\" run --data \"{directory}\"";
        var verb = Run("sc.exe", quiet: true, "query", ServiceName) == 0 ? "config" : "create";
        if (Run("sc.exe", verb, ServiceName, "binPath=", command, "start=", "auto", "obj=", @"NT AUTHORITY\LocalService", "DisplayName=", DisplayName) != 0) return 1;
        Run("sc.exe", "description", ServiceName, "An always-on device of your Yaparr account.");
        Run("sc.exe", "failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/30000/restart/300000");
        Run("netsh.exe", quiet: true, "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
        if (Run("netsh.exe", "advfirewall", "firewall", "add", "rule", $"name={Rule}", "dir=in", "action=allow", $"program={Target}", "enable=yes") != 0) return 1;
        if (Run("sc.exe", "start", ServiceName) != 0) return 1;

        Console.WriteLine($"Installed and started. Profile and log: {directory}");
        return 0;
    }

    [SupportedOSPlatform("windows")]
    public static int Uninstall()
    {
        if (!Administrator()) return 1;
        Stop();
        if (Run("sc.exe", "delete", ServiceName) != 0) return 1;
        Run("netsh.exe", quiet: true, "advfirewall", "firewall", "delete", "rule", $"name={Rule}");
        try { if (!string.Equals(Environment.ProcessPath, Target, StringComparison.OrdinalIgnoreCase)) OnceFree(() => File.Delete(Target)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Could not delete {Target}: {ex.Message}"); }
        // The profile holds the account key and the history: it is the person's to delete.
        Console.WriteLine("Removed. The profile folder was left where it is.");
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static bool Administrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return true;
        Console.Error.WriteLine("Run this from a terminal opened as administrator.");
        return false;
    }

    // A service says it has stopped a moment before its process has gone, and until then its file cannot be written or deleted.
    private static void OnceFree(Action change)
    {
        for (int tries = 1; ; tries++)
        {
            try { change(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && tries < 60) { Thread.Sleep(500); }
        }
    }

    // Stops the service and waits for it to say it has stopped.
    private static void Stop()
    {
        Run("sc.exe", quiet: true, "stop", ServiceName);
        for (int i = 0; i < 60 && Output("sc.exe", "query", ServiceName) is var state && state.Contains("PENDING", StringComparison.Ordinal) | state.Contains("RUNNING", StringComparison.Ordinal); i++)
            Thread.Sleep(500);
    }

    private static string Output(string program, params string[] arguments)
    {
        using var process = Process.Start(Start(program, arguments))!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text;
    }

    private static int Run(string program, params string[] arguments) => Run(program, quiet: false, arguments);

    private static int Run(string program, bool quiet, params string[] arguments)
    {
        using var process = Process.Start(Start(program, arguments))!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !quiet) Console.Error.WriteLine($"{program} failed: {text.Trim()}");
        return process.ExitCode;
    }

    private static ProcessStartInfo Start(string program, string[] arguments)
    {
        // From the system folder by full path, as this runs as administrator.
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, program)) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
