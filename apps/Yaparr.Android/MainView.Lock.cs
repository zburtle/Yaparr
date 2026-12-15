using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

// The app lock: the screen that asks for the passphrase, and its part of the settings (see AppLock).
public partial class MainView
{
    private void UnlockShowChanged(object? sender, RoutedEventArgs e) => UnlockBox.RevealPassword = UnlockShow.IsChecked == true;

    // The locked screen asks for what was chosen: a passphrase, or the Sync key.
    private void ShowLockScreen()
    {
        UnlockBox.PlaceholderText = AppLock.UsesSyncKey(_data.Directory) ? "Sync key" : "Passphrase";
        UnlockBiometricButton.IsVisible = BiometricUnlock.IsOn(_data.Directory);
        ShowOnly(LockPanel);
        // The fingerprint or face is asked for at once; the passphrase box is there beside it.
        if (UnlockBiometricButton.IsVisible) Avalonia.Threading.Dispatcher.UIThread.Post(() => UnlockBiometricClicked(null, new RoutedEventArgs()), Avalonia.Threading.DispatcherPriority.Background);
    }

    private async void UnlockBiometricClicked(object? sender, RoutedEventArgs e)
    {
        if (MainActivity.Instance is not { } activity || !LockPanel.IsVisible) return;
        UnlockBiometricButton.IsEnabled = false;
        var told = await BiometricUnlock.UnlockAsync(activity, _data.Directory);
        UnlockBiometricButton.IsEnabled = true;
        UnlockBiometricButton.IsVisible = BiometricUnlock.IsOn(_data.Directory);
        UnlockStatus.Text = told ?? "";
        if (told == null && LockPanel.IsVisible) LoadProfile();
    }

    private async void BiometricLockClicked(object? sender, RoutedEventArgs e)
    {
        if (MainActivity.Instance is not { } activity) return;
        BiometricLockButton.IsEnabled = false;
        if (BiometricUnlock.IsOn(_data.Directory)) { BiometricUnlock.TurnOff(_data.Directory); LockStatus.Text = "Unlocking with your fingerprint or face is off."; }
        else LockStatus.Text = await BiometricUnlock.TurnOnAsync(activity, _data.Directory);
        BiometricLockButton.IsEnabled = true;
        ShowBiometricLock();
    }

    // The button in the settings: only for a lock that is on, on a phone that has a fingerprint or face set up (or one already kept, to be turned off).
    private void ShowBiometricLock()
    {
        var on = AppLock.IsEnabled(_data.Directory);
        var kept = on && BiometricUnlock.IsOn(_data.Directory);
        if (!on) BiometricUnlock.TurnOff(_data.Directory);   // the lock was turned off: nothing is kept for it
        var offer = on && (kept || (MainActivity.Instance is { } activity && BiometricUnlock.Available(activity)));
        BiometricLockButton.IsVisible = BiometricLockNote.IsVisible = offer;
        BiometricLockButton.Content = kept ? "Stop unlocking with fingerprint or face" : "Unlock with fingerprint or face";
    }

    private async void UnlockClicked(object? sender, RoutedEventArgs e)
    {
        var passphrase = UnlockBox.Text ?? "";
        UnlockButton.IsEnabled = false;
        UnlockStatus.Text = "Checking…";
        var unlocked = await Task.Run(() => AppHost.Unlock(passphrase));   // slow on purpose
        UnlockButton.IsEnabled = true;
        UnlockBox.Text = "";
        UnlockStatus.Text = unlocked ? "" : AppLock.UsesSyncKey(_data.Directory) ? "That is not the Sync key." : "That is not the passphrase.";
        if (unlocked && LockPanel.IsVisible) LoadProfile();
    }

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
        ShowBiometricLock();
    }

    private void ShowLockChoice()
    {
        var own = LockOwnChoice.IsChecked == true;
        LockNewBox.IsVisible = LockAgainBox.IsVisible = own;
        LockSyncBox.IsVisible = !own;
    }

    private void LockChoiceChanged(object? sender, RoutedEventArgs e) => ShowLockChoice();

    private async void LockSetClicked(object? sender, RoutedEventArgs e)
    {
        var (current, passphrase, again, syncKey) = (LockOldBox.Text ?? "", LockNewBox.Text ?? "", LockAgainBox.Text ?? "", LockSyncBox.Text ?? "");
        var data = _data;
        var own = LockOwnChoice.IsChecked == true;
        await RunLockAsync(() => own ? AppLockSetup.UsePassphrase(data, current, passphrase, again) : AppLockSetup.UseSyncKey(data, current, syncKey));
    }

    private async void LockOffClicked(object? sender, RoutedEventArgs e)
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
