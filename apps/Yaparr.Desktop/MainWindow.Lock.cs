using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// The app lock's part of Settings, Devices (see AppLock).
public partial class MainWindow
{
    private void ShowLockState()
    {
        var on = AppLock.IsEnabled(_data.Directory);
        var byKey = on && AppLock.UsesSyncKey(_data.Directory);
        LockOldBox.IsVisible = LockOffButton.IsVisible = on;
        LockOldBox.PlaceholderText = byKey ? "Current Sync key" : "Current passphrase";
        LockSetButton.Content = on ? "Change" : "Turn on";
        // The Sync key is only offered to someone signed in to Yaparr Cloud; anyone else just sets a passphrase.
        var offer = AppLockSetup.CanUseSyncKey(_data);
        LockOwnChoice.IsVisible = LockSyncChoice.IsVisible = offer;
        if (!offer) LockOwnChoice.IsChecked = true;
        else if (on) (byKey ? LockSyncChoice : LockOwnChoice).IsChecked = true;   // the one in use
        LockSyncNote.Text = byKey ? "Yaparr opens with your Sync key." : "";
        LockSyncNote.IsVisible = byKey;
        LockOldBox.Text = LockNewBox.Text = LockAgainBox.Text = LockSyncBox.Text = "";
        ShowLockChoice();
    }

    private void ShowLockChoice()
    {
        var own = LockOwnChoice.IsChecked == true;
        LockNewBox.IsVisible = LockAgainBox.IsVisible = own;
        LockSyncBox.IsVisible = !own;
    }

    private void LockChoice_Changed(object? sender, RoutedEventArgs e) => ShowLockChoice();

    private async void LockSet_Click(object? sender, RoutedEventArgs e)
    {
        var (current, passphrase, again, syncKey) = (LockOldBox.Text ?? "", LockNewBox.Text ?? "", LockAgainBox.Text ?? "", LockSyncBox.Text ?? "");
        var data = _data;
        var own = LockOwnChoice.IsChecked == true;
        await RunLockAsync(() => own ? AppLockSetup.UsePassphrase(data, current, passphrase, again) : AppLockSetup.UseSyncKey(data, current, syncKey));
    }

    private async void LockOff_Click(object? sender, RoutedEventArgs e)
    {
        var (current, data) = (LockOldBox.Text ?? "", _data);
        await RunLockAsync(() => AppLockSetup.TurnOff(data, current));
    }

    // Off the screen's thread: the passphrase is slow to check on purpose, and turning the lock on or off rewrites files.
    private async Task RunLockAsync(Func<string> work)
    {
        LockSetButton.IsEnabled = LockOffButton.IsEnabled = false;
        LockStatus.Text = "Working…";
        var result = await Task.Run(work);
        LockSetButton.IsEnabled = LockOffButton.IsEnabled = true;
        ShowLockState();
        LockStatus.Text = result;
    }
}
