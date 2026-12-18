using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Diagnostics;
using Yaparr.Voice;

namespace Yaparr.AndroidApp;

// Sending logs to the developer, unless the person turned it off (Settings > Diagnostics). The making and sending of the reports is in Yaparr.AppCore
// (LogReporter), which the computer app uses too. A phone has no closing as such (Android ends an app when it likes), so "app closed" is sent
// when the session ends: the app was swiped away with nothing asking it to stay connected.
public sealed partial class Session
{
    private const int ReportLogLines = 2000;

    private FileLog? _fileLog;
    private LogReporter? _reports;
    private readonly DispatcherTimer _reportSoon = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _reportRetry = new() { Interval = TimeSpan.FromMinutes(10) };
    private long _callStartedTicks;
    private bool _closing;

    /// <summary>A call or a share just ended and its logs are being sent: the screen offers to say that something was wrong.</summary>
    public event Action? ReportOffered;

    /// <summary>This build has somewhere to send logs, so the setting is shown.</summary>
    public bool CanSendLogs => _reports?.Available == true;

    private void SetUpLogReports()
    {
        _fileLog = new FileLog(Path.Combine(_data.Directory, "logs"));
        // The session may be made by the background service, with no screen that has read the release's file yet.
        ReleaseAsset.Load(Android.App.Application.Context);
        _reports = new LogReporter(Path.Combine(_data.Directory, "log-reports"), ReleaseConfig.Current.LogServer,
            "android", typeof(Session).Assembly.GetName().Version?.ToString() ?? "?",
            $"Android {Android.OS.Build.VERSION.Release} on {Android.OS.Build.Manufacturer} {Android.OS.Build.Model}",
            () => _settings.SendLogs, () => _settings.LogReportName, () => _fileLog.Tail(ReportLogLines), NamesToHide,
            context: () => _node is { } node ? [node.GetConnectionPaths().Summary()] : []);
        _reports.Noted += () => UI(() => { if (!_closing) { _reportSoon.Stop(); _reportSoon.Start(); } });
        _reportSoon.Tick += (_, _) => { _reportSoon.Stop(); FlushAndSendReports(); };
        _reportRetry.Tick += (_, _) => SendReports();
        _reportRetry.Start();

        if (CrashNote.Take() is { } crash)
        {
            Log("the last run crashed: " + crash);
            _reports.Note(LogTrigger.Crash, "the last run crashed: " + crash);
        }
        FlushAndSendReports();
    }

    // Names of people and rooms do not go in a report.
    private IEnumerable<string> NamesToHide()
    {
        var names = new List<string>();
        if (_settings.DisplayName is { } own) names.Add(own);
        names.AddRange(_settings.KnownPeers.Select(p => p.Name));
        names.AddRange(_settings.PrivateRooms.Select(r => r.Label));
        if (_node is { } node) names.AddRange(node.ConnectedPeers.Select(p => p.DisplayName));
        names.AddRange(Chats.Select(c => c.Title));
        return names;
    }

    private void FlushAndSendReports()
    {
        try { _reports?.Flush(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log("could not make a log report: " + ex.Message); }
        SendReports();
    }

    private void SendReports()
    {
        if (_reports is not { On: true } reports) return;
        _ = Task.Run(async () =>
        {
            try { await reports.SendAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Log("could not send a log report: " + ex.Message); }
        });
    }

    /// <summary>The person turned sending on or off. Off: what was waiting is thrown away.</summary>
    public void SetSendLogs(bool on)
    {
        _settings.SendLogs = on;
        _data.SaveSettings(_settings);
        if (!on) _reports?.Discard();
    }

    /// <summary>Sends the logs now, with what the person says about them. True if they went, false if they wait to be sent later.</summary>
    public async Task<bool> SendLogsNowAsync(string trigger, string? comment)
    {
        if (_reports is not { On: true } reports) return false;
        reports.Note(trigger);
        _reportSoon.Stop();
        if (!reports.Flush(comment)) return false;
        return await Task.Run(() => reports.SendAsync()) == 0;
    }

    private void NoteCallEnded(VoiceSession session)
    {
        if (_reports is not { On: true } reports) return;
        var lines = new List<string> { $"call: {System.Diagnostics.Stopwatch.GetElapsedTime(_callStartedTicks).TotalMinutes:0.0} minutes, heard {session.HeardFrom.Count()} others" };
        foreach (var peer in session.HeardFrom)
        {
            var q = session.Quality(peer);
            lines.Add($"voice from {peer.Short}: {q.Received} packets, {q.Lost} made up ({q.LossRate * 100:0.0}%), {q.Underruns} gaps, {q.BufferMs} ms held back, {_node?.GetLink(peer).ToString() ?? "path unknown"}");
        }
        reports.Note(LogTrigger.CallEnded, lines.ToArray());
        OfferReport();
    }

    private void NoteForReport(string trigger, string what)
    {
        Log(what);
        _reports?.Note(trigger, what);
    }

    /// <summary>A share or a watch could not be started (the screen says so to the person itself).</summary>
    internal void NoteFailure(string trigger, string what) => NoteForReport(trigger, what);

    private void OfferReport()
    {
        if (!_closing && _reports is { On: true }) ReportOffered?.Invoke();
    }
}

/// <summary>
/// A crash on a phone is written to a file as it happens, and found by the next start. (Android ends apps without a word all the time, so a marker
/// that says "still running", as the computer app has, would cry wolf.) A crash in native code is not seen.
/// </summary>
internal static class CrashNote
{
    private static string Marker => Path.Combine(AppData.DefaultDirectory, "crashed.txt");

    public static void Install()
    {
        Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (_, e) => Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write(e.ExceptionObject as Exception);
    }

    private static void Write(Exception? exception)
    {
        try
        {
            Directory.CreateDirectory(AppData.DefaultDirectory);
            File.WriteAllText(Marker, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {exception?.ToString() ?? "no details"}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>What the last crash said, once; null when there was none.</summary>
    public static string? Take()
    {
        try
        {
            if (!File.Exists(Marker)) return null;
            var text = File.ReadAllText(Marker);
            File.Delete(Marker);
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
