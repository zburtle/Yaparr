using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Yaparr.Chat;

namespace Yaparr.Desktop;

// All the settings in one place over the window: a tree of sections on the left (Network has the VPN and the TURN relay under it) and
// the section's controls on the right.
public partial class MainWindow
{
    private IInputElement? _settingsOpener;

    // The devices signed in as you are listed while that section is showing, kept up to date as they connect and disconnect.
    private readonly Avalonia.Threading.DispatcherTimer _devicesTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    // Opens the settings on a section: "account", "privacy", "general", "notifications", "voice", "jellyfin", "network", "vpn", "turn", "cloud", "diagnostics" or "about".
    internal void ShowSettings(string section = "account")
    {
        section = section.ToLowerInvariant();   // the sections are found by their lower-case names; "Voice" used to land on the first one
        section = SectionMoved.GetValueOrDefault(section, section);
        if (!SettingsOverlay.IsVisible) _settingsOpener = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        AboutText.Text = $"Yaparr {Updater.CurrentVersion}\nServerless peer-to-peer chat over the BitTorrent DHT.";
        SettingsOverlay.IsVisible = true;
        var node = FindSettingsNode(SettingsTree.Items.OfType<TreeViewItem>(), section) ?? FindSettingsNode(SettingsTree.Items.OfType<TreeViewItem>(), "account")!;
        if (SettingsTree.SelectedItem == node) ShowSettingsSection(section); else SettingsTree.SelectedItem = node;
        // Focus goes into the sections, so the arrow keys work at once.
        Avalonia.Threading.Dispatcher.UIThread.Post(() => (SettingsPicker.IsVisible ? (Control)SettingsPicker : node).Focus());
    }

    // Sections that were folded into others (the keys are still used by older callers).
    private static readonly Dictionary<string, string> SectionMoved = new()
    {
        ["devices"] = "account", ["backup"] = "account", ["blocked"] = "privacy", ["appearance"] = "general",
    };

    private static TreeViewItem? FindSettingsNode(IEnumerable<TreeViewItem> items, string key)
    {
        foreach (var item in items)
        {
            if (item.Tag as string == key) return item;
            if (FindSettingsNode(item.Items.OfType<TreeViewItem>(), key) is { } child) return child;
        }
        return null;
    }

    private void CloseSettings()
    {
        if (!SettingsOverlay.IsVisible) return;
        SettingsOverlay.IsVisible = false;
        _devicesTimer.Stop();
        VoiceView.SetActive(false);
        VpnPanel.SetActive(false);
        TurnPanel.SetActive(false);
        HealthView.SetActive(false);
        // Focus goes back to where it was, so the keyboard carries on from the same place.
        (_settingsOpener as Control)?.Focus();
        _settingsOpener = null;
    }

    private void ShowSettingsSection(string key)
    {
        _devicesTimer.Tick -= DevicesTimer_Tick;
        _devicesTimer.Stop();
        if (key == "account")
        {
            RefreshDevices();
            _devicesTimer.Tick += DevicesTimer_Tick;
            _devicesTimer.Start();
        }
        VoiceView.SetActive(key == "voice");
        VpnPanel.SetActive(key == "vpn");
        TurnPanel.SetActive(key == "turn");
        HealthView.SetActive(key == "network");
        if (key == "network") NetworkView.Activate();
        if (key == "privacy") { RefreshBlocked(); ShowLockState(); }   // signing in to Yaparr Cloud since the last look adds the Sync key choice
        if (key == "network") ShowGatewayOption();
        if (key == "cloud") FillServerForm();
        if (key != "jellyfin") StopJellyfinQuick();
        if (key == "jellyfin") ShowJellyfinState();
        var sections = new (string Key, Control Panel)[]
        {
            ("account", SectionAccount), ("privacy", SectionPrivacy), ("general", SectionGeneral), ("notifications", SectionNotifications), ("voice", SectionVoice),
            ("jellyfin", SectionJellyfin), ("network", SectionNetwork), ("vpn", SectionVpn), ("turn", SectionTurn), ("cloud", SectionCloud),
            ("diagnostics", SectionDiagnostics), ("about", SectionAbout),
        };
        foreach (var (name, panel) in sections) panel.IsVisible = name == key;
    }

    private void DevicesTimer_Tick(object? sender, EventArgs e) => RefreshDevices();

    private void RefreshDevices()
    {
        if (_node == null) return;
        var now = DateTimeOffset.UtcNow;
        TouchThisDevice(now);
        var remembered = DeviceList.All(_settings).ToDictionary(d => d.Id);
        string NameOf(string id) => remembered.TryGetValue(id, out var known) ? known.Name : id[..8];
        var removed = _node.MyRevokedDevices.Select(d => d.Value).ToHashSet();
        var rows = new List<DeviceRow>();
        var live = new HashSet<string>();
        foreach (var d in _node.MyDevices)
        {
            live.Add(d.Id.Value);
            rows.Add(d.IsThisDevice
                ? new DeviceRow(d.Id.Value, NameOf(d.Id.Value), "this computer", IsThis: true)
                : new DeviceRow(d.Id.Value, NameOf(d.Id.Value), DescribeLink(d.Link), IsThis: false, CanRemove: true));
        }
        // The ones that are off: remembered by name, with when they were last there.
        foreach (var d in remembered.Values.Where(d => !live.Contains(d.Id) && !removed.Contains(d.Id)))
            rows.Add(new DeviceRow(d.Id, d.Name, "off  ·  " + DeviceList.SeenText(d.Seen, now), IsThis: false, CanForget: true, CanRemove: true));
        DeviceTable.ItemsSource = rows;
    }

    // This device is on the list, under the name of the computer until it is given another, and its last-seen time is brought up to date now and then.
    private void TouchThisDevice(DateTimeOffset now)
    {
        if (_node != null && DeviceList.Touch(_settings, _node.Id.Value, Environment.MachineName, DeviceList.Computer, now)) _data.SaveSettings(_settings);
    }

    private async void RenameDevice_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not string id) return;
        var name = await PromptDialog.AskAsync(this, "What do you call this device?", DeviceList.NameOf(_settings, id) ?? "", title: "Name the device");
        if (name == null || !DeviceList.Rename(_settings, id, name)) return;
        _data.SaveSettings(_settings);
        RefreshDevices();
    }

    private async void ForgetDevice_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not string id) return;
        var name = DeviceList.NameOf(_settings, id) ?? "this device";
        if (!await Dialogs.ConfirmAsync(this, "Forget " + name + "?",
                "It leaves the list on all your devices, and comes back if it is turned on again. This does not stop it from using your account; for a lost or stolen device use Remove.",
                "Forget", "Keep")) return;
        if (DeviceList.Forget(_settings, id)) _data.SaveSettings(_settings);
        RefreshDevices();
    }

    private async void RemoveDevice_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not string id || _node == null) return;
        var name = DeviceList.NameOf(_settings, id) ?? "this device";
        if (!await Dialogs.ConfirmAsync(this, "Remove " + name + "?", DeviceList.RemoveWarning, "Remove", "Keep")) return;
        try { _node.RevokeDevice(new Yaparr.Identity.PeerId(id)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { StatusText.Text = ex.Message; return; }
        if (DeviceList.Forget(_settings, id)) _data.SaveSettings(_settings);
        RefreshDevices();
    }

    private static string DescribeLink(PeerLink link) => link switch
    {
        PeerLink.Direct => "connected directly",
        PeerLink.Relayed => "connected through another member",
        PeerLink.ViaServer => "connected through the relay server",
        PeerLink.Reconnecting => "reconnecting",
        PeerLink.NotResponding => "connected, not responding",
        _ => "not connected",
    };

    private void Settings_Click(object? sender, RoutedEventArgs e) => ShowSettings();

    private void CloseSettings_Click(object? sender, RoutedEventArgs e) => CloseSettings();

    // Network is open whenever it, or the VPN or TURN relay under it, is the section on show. A click anywhere on its row, not only on its
    // arrow, selects it, and so opens it on the first click.
    private void SettingsTree_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SettingsTree).Properties.IsLeftButtonPressed || e.Source is not Avalonia.Visual source) return;
        if (source.FindAncestorOfType<ToggleButton>(includeSelf: true) != null) return;   // the arrow does its own
        if (source.FindAncestorOfType<TreeViewItem>(includeSelf: true) != NetworkNode) return;
        NetworkNode.IsExpanded = true;
    }

    private void SettingsTree_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SettingsTree.SelectedItem is not TreeViewItem { Tag: string key } item) return;
        // The focus goes with the selection: left on the section the settings opened on, that one stayed shaded as if it were picked too.
        if (SettingsTree.IsKeyboardFocusWithin && !item.IsFocused) item.Focus();
        if (key is "network" or "vpn" or "turn") NetworkNode.IsExpanded = true;
        SelectInPicker(key);
        ShowSettingsSection(key);
    }

    private void SelectInPicker(string key)
    {
        if (SettingsPicker.SelectedItem is ComboBoxItem { Tag: string current } && current == key) return;
        SettingsPicker.SelectedItem = SettingsPicker.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == key);
    }

    private void SettingsPicker_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SettingsPicker.SelectedItem is not ComboBoxItem { Tag: string key }) return;
        if (SettingsTree.SelectedItem is TreeViewItem { Tag: string current } && current == key) return;
        if (FindSettingsNode(SettingsTree.Items.OfType<TreeViewItem>(), key) is { } node) SettingsTree.SelectedItem = node;
    }

    // In a narrow window the list of sections would leave too little room for the page, so it becomes a drop-down above it.
    private const double SettingsNarrow = 640;

    private void SettingsOverlay_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < SettingsNarrow;
        if (SettingsPicker.IsVisible == narrow) return;
        SettingsPicker.IsVisible = narrow;
        SettingsTree.IsVisible = !narrow;
        SettingsGrid.ColumnDefinitions[0].Width = narrow ? new GridLength(0) : new GridLength(200);
        Grid.SetColumn(SettingsPage, narrow ? 0 : 1);
        Grid.SetColumnSpan(SettingsPage, narrow ? 2 : 1);
    }

    // A click on the dark area around the panel puts the settings away; a click on the panel itself does not reach it.
    private void SettingsOverlay_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == SettingsOverlay) CloseSettings();
    }

    private void SettingsOverlay_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseSettings();
        e.Handled = true;
    }

    // Ctrl+, opens the settings from anywhere in the window.
    private void OnSettingsKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.N)
        {
            e.Handled = true;
            if (NotificationsOverlay.IsVisible) CloseNotificationList(); else ShowNotificationList();
            return;
        }
        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.F)
        {
            e.Handled = true;
            if (SearchOverlay.IsVisible) CloseSearch(); else ShowSearch();
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.K)
        {
            e.Handled = true;
            _ = ShowChannelSwitcherAsync();
            return;
        }
        if (e.KeyModifiers != KeyModifiers.Control || e.Key != Key.OemComma) return;
        e.Handled = true;
        if (SettingsOverlay.IsVisible) CloseSettings(); else ShowSettings();
    }
}

/// <summary>One line of the devices table in the settings.</summary>
internal sealed record DeviceRow(string Id, string Device, string Connection, bool IsThis = false, bool CanForget = false, bool CanRemove = false);
