using System.Diagnostics;

namespace Yaparr.Desktop;

/// <summary>
/// A pop-up in macOS's Notification Centre for a new message. It is made with <c>osascript</c>, which every Mac has, because a notification of the
/// app's own needs the app to be a signed bundle that macOS knows; until then the pop-up shows under the name Script Editor and clicking it does not open
/// Yaparr. The text goes in as arguments of the script, never into its source, so nothing in a message can be run.
/// </summary>
internal static class MacNotifier
{
    public static bool Available => OperatingSystem.IsMacOS();

    private static readonly string[] Script =
    [
        "on run argv",
        "display notification (item 2 of argv) with title (item 1 of argv)",
        "end run",
    ];

    public static void Notify(string title, string text, Action<string>? log = null)
    {
        if (!Available) return;
        try
        {
            var start = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var line in Script) { start.ArgumentList.Add("-e"); start.ArgumentList.Add(line); }
            start.ArgumentList.Add(title);
            start.ArgumentList.Add(text);
            var process = Process.Start(start);
            // Not waited for here: the pop-up is shown by the time it ends, and nothing depends on it.
            _ = Task.Run(async () =>
            {
                try
                {
                    using (process) { await process!.WaitForExitAsync(); if (process.ExitCode != 0) log?.Invoke("a pop-up was refused: " + (await process.StandardError.ReadToEndAsync()).Trim()); }
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { log?.Invoke("could not show a pop-up: " + ex.Message); }
    }
}
