using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Velopack;
using Yaparr.Updates;

namespace Yaparr.Desktop;

// A copy installed by Velopack updates in place (docs/installer-and-updates.md): a new version is downloaded, checked and unpacked while the app runs,
// and a bar then says it is ready. "Restart now" closes the app, Velopack swaps the files and starts it again in a second or two. Left alone, the update
// is applied the next time Yaparr starts. The same bar says, once, which version this is after an update. Its cross hides it until the next start; the
// Help menu then still says an update is ready.
public partial class MainWindow
{
    private (UpdateInfo Info, VelopackAsset Asset)? _readyUpdate;
    private Task? _gettingReady;
    // The version whose bar the person hid: a newer one shows the bar again.
    private Version? _hiddenUpdate;

    // From a check (at start, every few hours after, quietly in the background) or from the Help menu (with the download shown, as the person asked).
    private async Task GetUpdateReadyAsync(UpdateInfo update, bool manual)
    {
        if (_readyUpdate is { } ready && ready.Info.Version >= update.Version)
        {
            ShowUpdateReady(manual);
            if (manual) await AskToRestartAsync();
            return;
        }
        // A check from the menu while the one in the background is still downloading waits for it rather than downloading again.
        if (_gettingReady is { } running)
        {
            if (manual) StatusText.Text = $"Getting Yaparr {update.Version} ready…";
            await running;
            if (manual && _readyUpdate != null) await AskToRestartAsync();
            return;
        }

        VelopackAsset? asset = null;
        if (manual)
        {
            var size = update.Size > 0 ? $" ({update.Size / 1_048_576} MB)" : "";
            var (path, error) = await DownloadDialog.RunAsync(this, $"Getting Yaparr {update.Version}",
                $"Downloading Yaparr {update.Version}{size}. Yaparr keeps running, and restarts in a second or two to use it.",
                async (progress, ct) =>
                {
                    var package = await Updater.DownloadAsync(update, ct, progress);
                    asset = await Updater.PrepareVelopackAsync(update, package, ct);
                    return package;
                });
            if (path == null || asset == null)
            {
                if (error != null) throw new InvalidOperationException(error);
                StatusText.Text = "The update was cancelled.";
                return;
            }
        }
        else
        {
            // Quietly, but not invisibly: the line at the bottom says so while it downloads, and says so if it could not.
            var getting = $"Getting Yaparr {update.Version} ready in the background…";
            StatusText.Text = getting;
            var work = Task.Run(async () =>
            {
                var package = await Updater.DownloadAsync(update, _cts.Token);
                asset = await Updater.PrepareVelopackAsync(update, package, _cts.Token);
            });
            _gettingReady = work;
            try { await work; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Write("update: could not get the update ready: " + ex);
                StatusText.Text = $"Yaparr {update.Version} could not be downloaded ({ex.Message}). Yaparr tries again later.";
                return;
            }
            finally { _gettingReady = null; }
            if (StatusText.Text == getting) StatusText.Text = "";
        }

        _readyUpdate = (update, asset!);
        ShowUpdateReady(manual);
        if (manual) await AskToRestartAsync();
    }

    // Shows the bar, unless the person hid it for this version (a check from the menu shows it again).
    private void ShowUpdateReady(bool evenIfHidden = false)
    {
        if (_readyUpdate is not { } ready) return;
        var version = ready.Info.Version;
        CheckUpdatesItem.Header = $"Restart to update to {version}…";
        if (evenIfHidden || _hiddenUpdate == null || version > _hiddenUpdate)
        {
            _hiddenUpdate = null;
            HelpMenu.Header = "_Help";
            var security = SecurityUpdates.Behind(_settings.SecurityLevelSeen) ? ", with a security fix" : "";
            UpdateReadyText.Text = $"Yaparr {version} is ready{security}. Restart to use it, or it is used the next time Yaparr starts.";
            RestartToUpdateButton.IsVisible = true;
            UpdateReadyBar.IsVisible = true;
        }
        // The security notice says the same thing; with an update ready, the bar above says it instead.
        ShowSecurityNotice();
    }

    // The first start after an update: which version this is now, and a link to what changed in it.
    private void ShowUpdated()
    {
        var current = Updater.CurrentVersion;
        var last = _settings.LastRunVersion;
        if (last != current.ToString(3))
        {
            _settings.LastRunVersion = current.ToString(3);
            _data.SaveSettings(_settings);
        }
        if (!Updater.WasUpdated(last, current) || Program.UpdateFailed || _readyUpdate != null) return;
        _log.Write($"updated from {last} to {current}");
        UpdateReadyText.Text = $"Yaparr was updated to {current}.";
        RestartToUpdateButton.IsVisible = false;
        UpdateReadyBar.IsVisible = true;
    }

    private void HideUpdateBar_Click(object? sender, RoutedEventArgs e)
    {
        UpdateReadyBar.IsVisible = false;
        if (_readyUpdate is not { } ready) return;
        // Still there in the Help menu, which is marked so that it can be found.
        _hiddenUpdate = ready.Info.Version;
        HelpMenu.Header = "_Help •";
        ShowSecurityNotice();
    }

    private async Task AskToRestartAsync()
    {
        if (_readyUpdate is not { } ready) return;
        if (await UpdateDialog.AskAsync(this, ready.Info.Version, Updater.CurrentVersion, ready.Info.Notes, title: "Update ready",
                question: "The new version is ready. Restart now to use it?", yes: "Restart now"))
            await RestartToUpdateAsync();
    }

    // With an update ready, its notes (and the choice to restart); after an update, the release's page.
    private async void UpdateNotes_Click(object? sender, RoutedEventArgs e)
    {
        if (_readyUpdate != null)
        {
            await AskToRestartAsync();
            return;
        }
        try { await GetTopLevel(this)!.Launcher.LaunchUriAsync(new Uri(Updater.ReleasePage(Updater.CurrentVersion))); }
        catch (Exception ex) { _log.Write("could not open the release page: " + ex.Message); }
    }

    private async void RestartToUpdate_Click(object? sender, RoutedEventArgs e) => await RestartToUpdateAsync();

    private async Task RestartToUpdateAsync()
    {
        if (_readyUpdate is not { } ready) return;
        if (_voice != null && !await Dialogs.ConfirmAsync(this, "Restart Yaparr?", "The call you are in will end.", "Restart now", "Later")) return;
        try
        {
            Updater.ApplyOnExit(ready.Asset);
        }
        catch (Exception ex)
        {
            _log.Write("update: could not start Velopack's updater: " + ex);
            StatusText.Text = "Could not restart into the update. It is used the next time Yaparr starts.";
            return;
        }
        // Velopack's updater waits for this process to end, then swaps the files and starts the new version.
        _restarting = true;
        _quitting = true;
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
