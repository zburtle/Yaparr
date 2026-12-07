using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Updates;

namespace Yaparr.Desktop;

// The notice that stays while this version is missing a security fix, and the choice to connect only with post-quantum encryption.
public partial class MainWindow
{
    // Before the node starts, so that nobody it turns away gets in first.
    private void SetUpSecurity()
    {
        if (_node is not { } node) return;
        node.RequirePostQuantum = _settings.RequirePostQuantum;
        node.RefusedPeersChanged += () => UI(ShowNotUpdated);
        RequirePostQuantumItem.IsChecked = _settings.RequirePostQuantum;
        RequirePostQuantumItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != ToggleButton.IsCheckedProperty) return;
            _settings.RequirePostQuantum = RequirePostQuantumItem.IsChecked == true;
            _data.SaveSettings(_settings);
            if (_node != null) _node.RequirePostQuantum = _settings.RequirePostQuantum;
            ShowNotUpdated();
        };
        ShowSecurityNotice();
        // A Flatpak does not look for updates itself, but it can still be told that one matters.
        if (Updater.IsFlatpak && _settings.CheckForUpdates) _ = CheckFlatpakSecurityAsync();
    }

    private async Task CheckFlatpakSecurityAsync()
    {
        try
        {
            if (await Updater.LatestSecurityLevelAsync(_cts.Token) is { } level) NoteSecurityLevel(level);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.Write("could not look for security updates: " + ex.Message); }
    }

    // What a signed manifest of the latest release said.
    private void NoteSecurityLevel(int level)
    {
        if (_settings.SecurityLevelSeen != level)
        {
            _settings.SecurityLevelSeen = level;
            _data.SaveSettings(_settings);
        }
        ShowSecurityNotice();
    }

    // While an update is ready and its bar is showing, that bar says it has the fix, so this one steps aside; if that bar is hidden, this one comes back
    // and restarts into the update rather than looking for it again.
    private void ShowSecurityNotice()
    {
        SecurityBar.IsVisible = SecurityUpdates.Behind(_settings.SecurityLevelSeen) && !(_readyUpdate != null && UpdateReadyBar.IsVisible);
        SecurityText.Text = Updater.IsFlatpak ? SecurityUpdateNotice.FlatpakText : SecurityUpdateNotice.Text;
        SecurityUpdateButton.IsVisible = !Updater.IsFlatpak && Updater.Repository is not null;
        SecurityUpdateButton.Content = _readyUpdate != null ? "Restart now" : "Update";
    }

    private void SecurityUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (_readyUpdate != null) _ = RestartToUpdateAsync();
        else _ = CheckForUpdateAsync(manual: true);
    }
}
