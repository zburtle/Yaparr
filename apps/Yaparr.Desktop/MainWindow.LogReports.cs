using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Voice;

namespace Yaparr.Desktop;

// Sending logs to the developer, unless the person turned it off (Settings > Diagnostics): what is noted when, and the "Something was wrong" bar.
// The making and sending of the reports is in Yaparr.AppCore (LogReporter), which the phone app uses too.
public partial class MainWindow
{
    private const int ReportLogLines = 2000;

    private LogReporter? _reports;
    // What happens close together (a call ends, and with it a share and a watch) goes in one report.
    private readonly DispatcherTimer _reportSoon = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _reportRetry = new() { Interval = TimeSpan.FromMinutes(10) };
    private readonly DispatcherTimer _reportBarTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private long _callStartedTicks;
    private bool _closing;
    // How this computer shares a screen (the desktop, FFmpeg and its encoders), looked up once a share or a watch begins.
    private string? _sharingSystem;

    private void SetUpLogReports(bool lastRunCrashed)
    {
        _reports = new LogReporter(Path.Combine(_data.Directory, "log-reports"), ReleaseConfig.Current.LogServer,
            "desktop", Updater.CurrentVersion.ToString(), $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
            () => _settings.SendLogs, () => _settings.LogReportName, () => _log.Tail(ReportLogLines), NamesToHide,
            context: () => _node is { } node ? [node.GetConnectionPaths().Summary()] : []);
        _reports.Noted += () => UI(() => { if (!_closing) { _reportSoon.Stop(); _reportSoon.Start(); } });
        _reportSoon.Tick += (_, _) => { _reportSoon.Stop(); FlushAndSendReports(); };
        _reportRetry.Tick += (_, _) => SendReports();
        _reportRetry.Start();
        _reportBarTimer.Tick += (_, _) => HideReportBar();

        LogReportSettings.IsVisible = _reports.Available;
        SendLogsBox.IsChecked = _settings.SendLogs;
        LogNameBox.Text = _settings.LogReportName;
        ShowLogReportControls();
        SendLogsBox.IsCheckedChanged += (_, _) =>
        {
            _settings.SendLogs = SendLogsBox.IsChecked == true;
            _data.SaveSettings(_settings);
            if (!_settings.SendLogs) { _reports.Discard(); HideReportBar(); }
            _log.Write("sending logs to the developer turned " + (_settings.SendLogs ? "on" : "off"));
            ShowLogReportControls();
        };
        LogNameBox.LostFocus += (_, _) => SaveLogName();

        // The crash is reported before this run has written much, so the end of the log is the end of the run that crashed.
        if (lastRunCrashed) _reports.Note(LogTrigger.Crash, "the last run did not end by closing");
        FlushAndSendReports();
    }

    private void ShowLogReportControls() => LogNameBox.IsEnabled = SendLogsNowButton.IsEnabled = _settings.SendLogs;

    private void SaveLogName()
    {
        var name = string.IsNullOrWhiteSpace(LogNameBox.Text) ? null : LogNameBox.Text.Trim();
        if (name == _settings.LogReportName) return;
        _settings.LogReportName = name;
        _data.SaveSettings(_settings);
    }

    // Names of people and rooms do not go in a report.
    private IEnumerable<string> NamesToHide()
    {
        var names = new List<string>();
        if (_settings.DisplayName is { } own) names.Add(own);
        names.AddRange(_settings.KnownPeers.Select(p => p.Name));
        names.AddRange(_settings.PrivateRooms.Select(r => r.Label));
        if (_node is { } node)
        {
            names.AddRange(node.ConnectedPeers.Select(p => p.DisplayName));
            names.AddRange(node.Rooms.Select(r => r.Name));
        }
        return names;
    }

    private void FlushAndSendReports()
    {
        try
        {
            if (_reports?.Flush() == true) _log.Write("made a log report for the developer");
        }
        catch (Exception ex) { _log.Write("could not make a log report: " + ex.Message); }
        SendReports();
    }

    private void SendReports()
    {
        if (_reports is not { On: true } reports) return;
        var token = _cts.Token;
        _ = Task.Run(async () =>
        {
            try { await reports.SendAsync(token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Write("could not send a log report: " + ex.Message); }
        });
    }

    // The app is closing: the report is written to disk, and given a moment to leave. If it cannot, it goes at the next start.
    private void SendReportsOnClose()
    {
        _reportSoon.Stop();
        _reportRetry.Stop();
        if (_reports is not { On: true } reports) return;
        try
        {
            reports.Flush();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Task.Run(() => reports.SendAsync(limit.Token)).Wait(TimeSpan.FromSeconds(2.5));
        }
        catch (Exception ex) { _log.Write("the last log report waits for the next start: " + ex.GetBaseException().Message); }
    }

    // ---- what is noted ----

    private void NoteCallEnded(VoiceSession session)
    {
        if (_reports is not { On: true } reports) return;
        var lines = new List<string> { $"call: {Stopwatch.GetElapsedTime(_callStartedTicks).TotalMinutes:0.0} minutes, heard {session.HeardFrom.Count()} others" };
        foreach (var peer in session.HeardFrom)
        {
            var q = session.Quality(peer);
            lines.Add($"voice from {peer.Short}: {q.Received} packets, {q.Lost} made up ({q.LossRate * 100:0.0}%), {q.Underruns} gaps, {q.BufferMs} ms held back, {_node?.GetLink(peer).ToString() ?? "path unknown"}");
        }
        reports.Note(LogTrigger.CallEnded, lines.ToArray());
        OfferToSayWhatWasWrong();
    }

    private void NoteSharing(string trigger, string what)
    {
        if (_reports is not { On: true } reports) return;
        reports.Note(trigger, _sharingSystem is { } system ? [what, system] : [what]);
    }

    private void LookUpSharingSystem()
    {
        if (_reports is not { On: true } || _sharingSystem != null) return;
        _ = Task.Run(async () =>
        {
            try { _sharingSystem = await Yaparr.Screen.ScreenDiagnostics.BuildAsync(); }
            catch (Exception ex) { _log.Write("could not look up how this computer shares: " + ex.Message); }
        });
    }

    // ---- the person's own say ----

    private void OfferToSayWhatWasWrong()
    {
        if (_closing || _reports is not { On: true }) return;
        LogReportBar.IsVisible = true;
        _reportBarTimer.Stop();
        _reportBarTimer.Start();
    }

    private void HideReportBar()
    {
        _reportBarTimer.Stop();
        LogReportBar.IsVisible = false;
    }

    private void HideReportBar_Click(object? sender, RoutedEventArgs e) => HideReportBar();

    private async void SomethingWasWrong_Click(object? sender, RoutedEventArgs e)
    {
        HideReportBar();
        await SayWhatWasWrongAsync(LogTrigger.UserReport, "What went wrong? For example: echo, choppy voices, a blurry or frozen screen.", "Something was wrong");
    }

    private async void SendLogsNow_Click(object? sender, RoutedEventArgs e)
    {
        SaveLogName();
        await SayWhatWasWrongAsync(LogTrigger.Manual, "Anything to tell the developer about it? You can leave this empty.", "Send logs now");
    }

    private async Task SayWhatWasWrongAsync(string trigger, string prompt, string title)
    {
        var comment = await PromptDialog.AskAsync(this, prompt, title: title);
        if (comment == null || _reports is not { On: true } reports) return;
        reports.Note(trigger);
        _reportSoon.Stop();
        if (!reports.Flush(comment)) { StatusText.Text = "Couldn't save the report."; return; }
        StatusText.Text = "Sending your logs…";
        try
        {
            int waiting = await Task.Run(() => reports.SendAsync(_cts.Token));
            StatusText.Text = waiting == 0 ? "Your logs were sent. Thank you." : "Couldn't send your logs now. Yaparr will try again later.";
        }
        catch (OperationCanceledException) { }
    }
}
