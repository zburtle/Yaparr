using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;

namespace Yaparr.AndroidApp;

// Sending logs to the developer: the setting in Settings > Diagnostics, and the bar that asks after a call or a share whether something was wrong.
public sealed partial class MainView
{
    private DispatcherTimer? _reportBarTimer;

    private void ShowLogSettings()
    {
        LogSection.IsVisible = _session?.CanSendLogs == true;
        SendLogsCheck.IsChecked = _settings.SendLogs;
        LogNameBox.Text = _settings.LogReportName;
        LogNameBox.IsEnabled = SendLogsNowButton.IsEnabled = _settings.SendLogs;
        SendLogsStatus.Text = "";
    }

    private void SendLogsChanged(object? sender, RoutedEventArgs e)
    {
        _session?.SetSendLogs(SendLogsCheck.IsChecked == true);
        LogNameBox.IsEnabled = SendLogsNowButton.IsEnabled = _settings.SendLogs;
        if (!_settings.SendLogs) HideReportBar();
    }

    private void LogNameChanged(object? sender, RoutedEventArgs e)
    {
        _settings.LogReportName = string.IsNullOrWhiteSpace(LogNameBox.Text) ? null : LogNameBox.Text.Trim();
        _data.SaveSettings(_settings);
    }

    private async void SendLogsNowClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        LogNameChanged(sender, e);
        SendLogsStatus.Text = "Sending your logs…";
        bool sent = await _session.SendLogsNowAsync(LogTrigger.Manual, null);
        SendLogsStatus.Text = sent ? "Your logs were sent. Thank you." : "Couldn't send your logs now. Yaparr will try again later.";
    }

    private void ShowReportBar()
    {
        ReportBar.IsVisible = true;
        if (_reportBarTimer == null)
        {
            _reportBarTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            // Not taken away from under someone who is writing in it.
            _reportBarTimer.Tick += (_, _) => { if (string.IsNullOrEmpty(ReportComment.Text) && !ReportComment.IsFocused) HideReportBar(); };
        }
        _reportBarTimer.Stop();
        _reportBarTimer.Start();
    }

    private void HideReportBar()
    {
        _reportBarTimer?.Stop();
        ReportBar.IsVisible = false;
        ReportComment.Text = "";
    }

    private void ReportCloseClicked(object? sender, RoutedEventArgs e) => HideReportBar();

    private async void ReportWrongClicked(object? sender, RoutedEventArgs e)
    {
        var comment = ReportComment.Text;
        HideReportBar();
        if (_session != null) await _session.SendLogsNowAsync(LogTrigger.UserReport, comment);
    }
}
