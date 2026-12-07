using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Velopack;

namespace Yaparr.Desktop;

// A copy installed by Velopack updates in place (docs/installer-and-updates.md): a new version is downloaded, checked and unpacked while the app runs,
// and a bar then says it is ready. "Restart now" closes the app, Velopack swaps the files and starts it again in a second or two. Left alone, the update
// is applied the next time Yaparr starts.
public partial class MainWindow
{
    private (UpdateInfo Info, VelopackAsset Asset)? _readyUpdate;
    private Task? _gettingReady;

    // From the check at start (quietly, in the background) or from the Help menu (with the download shown, as the person asked for it).
    private async Task GetUpdateReadyAsync(UpdateInfo update, bool manual)
    {
        if (_readyUpdate is { } ready && ready.Info.Version >= update.Version)
        {
            ShowUpdateReady();
            if (manual) await AskToRestartAsync();
            return;
        }
        // A check from the menu while the one from the start is still downloading waits for it rather than downloading again.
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
            var work = Task.Run(async () =>
            {
                var package = await Updater.DownloadAsync(update, _cts.Token);
                asset = await Updater.PrepareVelopackAsync(update, package, _cts.Token);
            });
            _gettingReady = work;
            try { await work; }
            finally { _gettingReady = null; }
        }

        _readyUpdate = (update, asset!);
        ShowUpdateReady();
        if (manual) await AskToRestartAsync();
    }

    private void ShowUpdateReady()
    {
        if (_readyUpdate is not { } ready) return;
        UpdateReadyText.Text = $"Yaparr {ready.Info.Version} is ready. Restart to use it, or it is used the next time Yaparr starts.";
        UpdateReadyBar.IsVisible = true;
    }

    private async Task AskToRestartAsync()
    {
        if (_readyUpdate is not { } ready) return;
        if (await UpdateDialog.AskAsync(this, ready.Info.Version, Updater.CurrentVersion, ready.Info.Notes, title: "Update ready",
                question: "The new version is ready. Restart now to use it?", yes: "Restart now"))
            await RestartToUpdateAsync();
    }

    private async void UpdateNotes_Click(object? sender, RoutedEventArgs e) => await AskToRestartAsync();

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
