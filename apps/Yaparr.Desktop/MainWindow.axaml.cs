using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yaparr.Chat;
using Yaparr.Diagnostics;
using Yaparr.Identity;

namespace Yaparr.Desktop;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ConversationVm> _conversations = new();
    private readonly Dictionary<ChatRoom, ConversationVm> _roomConversations = new();
    private readonly Dictionary<PeerId, ConversationVm> _directConversations = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _linkTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private AppData _data = null!;
    private AppSettings _settings = new();
    private VpnController _vpn = null!;
    private FileLog _log = null!;
    private CallQualityLog? _callQuality;
    private ChatNode? _node;
    private Yaparr.History.Sqlite.SqliteHistoryStore? _historyStore;
    private ConversationVm? _selected;
    private bool _started;

    public MainWindow()
    {
        InitializeComponent();
        WirePlusPicker();
        WireActivities();
        WireMessageScroll();
        ShipPanel.IsVisible = EmptyPanel.IsVisible && FitzgeraldShip.IsHerDay(DateTime.Now);
        Ship.ShipClicked += () => _ = OpenLinkAsync(FitzgeraldShip.SongUrl);
        InputShip.ShipClicked += () => _ = OpenLinkAsync(FitzgeraldShip.SongUrl);
        if (FitzgeraldShip.IsHerDay(DateTime.Now))
            InputBox.PropertyChanged += (_, e) =>
            {
                if (e.Property == TextBox.TextProperty || e.Property == InputElement.IsFocusedProperty || e.Property == IsEnabledProperty) ShowInputShip();
            };
        UseMenuRowAsTitleBar();
        // The box takes several lines (a pasted report, say), so Enter has to be caught before the box turns it into a new line; Shift+Enter is the new line.
        InputBox.AddHandler(KeyDownEvent, InputBox_KeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        // The message box handles Ctrl+V itself (and marks it handled), so its own key handler never sees it: look on the way down.
        AddHandler(KeyDownEvent, OnPasteKey, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPushToTalkKey, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnPushToTalkKey, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnSettingsKey, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPauseKey, RoutingStrategies.Tunnel);
        // The tree items handle a press themselves (to select), so this has to look on the way down, before they do.
        SettingsTree.AddHandler(PointerPressedEvent, SettingsTree_PointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPushToTalkPointer, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnPushToTalkPointer, RoutingStrategies.Tunnel);
        // A key held while this window loses the focus would never be seen coming up.
        Deactivated += (_, _) => { if (_voice != null && _pushToTalkHook == null && _portalShortcut == null) _voice.PushToTalkHeld = false; };
        RoomList.ItemsSource = _roomItems;
        _roomItems.CollectionChanged += (_, _) => NoRoomsHint.IsVisible = _roomItems.Count == 0 && _node != null;
        MessageList.PropertyChanged += (_, e) => { if (e.Property == ItemsControl.ItemCountProperty) UpdateChatEmptyHint(); };
        ChatList.ItemsSource = _chatItems;
        _conversations.CollectionChanged += SyncConversationLists;
        WirePinning();
        ToolTip.SetTip(InfoIcon, "Yaparr v" + Updater.CurrentVersion);
        ToolTip.SetTip(PeersIcon, "Starting…");
        ToolTip.SetTip(NetworkIcon, "Checking the network…");
        ToolTip.SetTip(VpnIcon, "VPN: off");
        // The icons only say what they mean in their tooltips, so a click on one goes to where it is explained and changed.
        foreach (var (icon, section) in new[] { (PeersIcon, "network"), (NetworkIcon, "network"), (VpnIcon, "vpn"), (InfoIcon, "about") })
        {
            icon.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
            icon.Background = Avalonia.Media.Brushes.Transparent;   // clickable all over, not only on the lines of the drawing
            icon.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left) ShowSettings(section); };
        }

        // The bar under the window shows only the latest alert, and clears itself after a while.
        var alertTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        alertTimer.Tick += (_, _) => { alertTimer.Stop(); StatusText.Text = ""; };
        StatusText.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBlock.TextProperty) return;
            bool has = !string.IsNullOrEmpty(StatusText.Text);
            AlertBar.IsVisible = has;
            alertTimer.Stop();
            if (has) alertTimer.Start();
        };
        SelectOnRightClick(RoomList);
        SelectOnRightClick(ChatList);
        SelectOnRightClick(MessageList);
        SetUpMessageActions();
        SelectOnRightClick(PeopleList);
        // The list is rebuilt every few seconds; doing that under an open right-click menu closed the menu and let the person's
        // hover card take its place. While the menu is open the list stays as it is (and shows no hover cards); it catches up after.
        if (PeopleList.ContextMenu is { } peopleMenu)
        {
            peopleMenu.Opened += (_, _) => { _peopleMenuOpen = true; ToolTip.SetServiceEnabled(PeopleList, false); };
            peopleMenu.Closed += (_, _) =>
            {
                _peopleMenuOpen = false;
                ToolTip.SetServiceEnabled(PeopleList, true);
                if (_peopleStale) { _peopleStale = false; RefreshPeers(); }
            };
        }
        Opened += async (_, _) =>
        {
            if (_started) return;
            _started = true;
            try { await StartAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { await StartupFailedAsync(ex); }
            finally { HideSplash(); }
        };
        Closing += (_, e) =>
        {
            if (_settings == null) return;   // closed at the app lock, before anything was loaded
            if (KeepRunningOnClose(e)) { e.Cancel = true; HideToTray(); return; }
            WindowsPopups.Clear();   // a toast left in the notification centre would start the program again just to find nothing to answer
            Shutdown();
        };
    }

    // The sidebar shows the rooms and the direct chats in lists of their own, kept in step with the one list of all conversations.
    private readonly ObservableCollection<ConversationVm> _roomItems = new(), _chatItems = new();
    private bool _selecting;

    private void SyncConversationLists(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) { _roomItems.Clear(); _chatItems.Clear(); return; }
        foreach (var gone in e.OldItems?.OfType<ConversationVm>() ?? Enumerable.Empty<ConversationVm>()) { _roomItems.Remove(gone); _chatItems.Remove(gone); }
        foreach (var added in e.NewItems?.OfType<ConversationVm>() ?? Enumerable.Empty<ConversationVm>()) (added.InRoomList ? _roomItems : _chatItems).Add(added);
    }

    // One conversation is open at a time, in whichever of the two lists it is; picking in one list clears the other.
    private void SelectConversation(ConversationVm? conv)
    {
        _selecting = true;
        try
        {
            if (conv == null || conv.InRoomList) ChatList.SelectedItem = null;
            if (conv == null || !conv.InRoomList) RoomList.SelectedItem = null;
        }
        finally { _selecting = false; }
        (conv is { InRoomList: false } ? ChatList : RoomList).SelectedItem = conv;
    }

    private static void SelectOnRightClick(ListBox list) =>
        list.AddHandler(PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            if (!e.GetCurrentPoint(list).Properties.IsRightButtonPressed) return;
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>() is { } item) item.IsSelected = true;
        }, RoutingStrategies.Tunnel);

    // A backup is a copy of everything Yaparr keeps for you. It is restored on a computer that has no account yet, from the
    // first-start screen, and that computer becomes another device of your account (the original can stay in use).
    private async void BackupProfile_Click(object? sender, RoutedEventArgs e) => await BackupProfileAsync();

    private async Task BackupProfileAsync()
    {
        if (_node == null) return;
        var choice = await Dialogs.ChoiceAsync(this, "Back up profile",
            "A backup holds your private identity key, your room keys and your message history.\n\n" +
            "Lock it with a passphrase and the file is safe to keep anywhere, such as a cloud drive or an email to yourself: without the passphrase it is unreadable. " +
            "There is no way to get the passphrase back, so don't lose it.\n\n" +
            "Without a passphrase, anyone with the file can impersonate you and read your rooms, so it has to stay somewhere only you can get at.\n\n" +
            "To use it, choose Restore a backup on the first-start screen of a computer that has no account yet. " +
            "That computer becomes another device of your account, so this one can carry on being used alongside it.",
            "Lock with a passphrase", "No passphrase", "Cancel");
        if (choice is not ("Lock with a passphrase" or "No passphrase")) return;

        string? passphrase = null;
        if (choice == "Lock with a passphrase")
        {
            passphrase = await AskNewBackupPassphraseAsync();
            if (passphrase == null) return;
        }

        var path = await Dialogs.PickSaveAsync(this, "Back up profile",
            $"Yaparr-backup-{_settings.DisplayName}-{DateTime.Now:yyyyMMdd}" + (passphrase == null ? ".zip" : ".yapbak"),
            passphrase == null ? Dialogs.Zip : Dialogs.LockedBackup);
        if (path == null) return;

        try
        {
            StatusText.Text = "Making the backup…";
            await Task.Run(() => _data.ExportProfile(path, passphrase));
            StatusText.Text = "Backup saved to " + path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "Backup failed: " + ex.Message;
        }
    }

    // Asks for the passphrase twice, since a typing slip would make the backup useless. Null if the person backs out.
    private async Task<string?> AskNewBackupPassphraseAsync()
    {
        while (true)
        {
            var first = await PromptDialog.AskAsync(this, $"Choose a passphrase for the backup (at least {ProfileCipher.MinPassphraseLength} characters; a few words in a row are easy to remember):", secret: true);
            if (first == null) return null;
            if (ProfileCipher.CheckPassphrase(first) is { } problem) { await Dialogs.MessageAsync(this, "Back up profile", problem); continue; }
            var again = await PromptDialog.AskAsync(this, "Type it again to make sure:", secret: true);
            if (again == null) return null;
            if (again == first) return first;
            await Dialogs.MessageAsync(this, "Back up profile", "The two passphrases are not the same. Try again.");
        }
    }

    private bool _restarting;

    // Starts Yaparr again with the same arguments and closes this one.
    private void RestartApp()
    {
        _restarting = true;
        var args = Environment.GetCommandLineArgs().Skip(1).Where(a => !a.StartsWith(DeepLink.Scheme, StringComparison.OrdinalIgnoreCase)).Select(a => $"\"{a}\"");
        if (Environment.ProcessPath is { } exe)
        {
            var start = new ProcessStartInfo(exe, string.Join(' ', args)) { UseShellExecute = false };
            start.Environment[Program.RestartVariable] = "1";
            Process.Start(start);
        }
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    private void Exit_Click(object? sender, RoutedEventArgs e) => Quit();

    private async void CheckUpdates_Click(object? sender, RoutedEventArgs e) => await CheckForUpdateAsync(manual: true);

    private async void OpenLicences_Click(object? sender, RoutedEventArgs e)
    {
        var path = Path.Combine(Yaparr.AppCore.ReleaseConfig.DataFilesDirectory, "THIRD-PARTY-NOTICES.txt");
        try
        {
            if (!await Launcher.LaunchFileInfoAsync(new FileInfo(path)))
                await Dialogs.MessageAsync(this, "Yaparr", "The licences are in " + path);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            await Dialogs.MessageAsync(this, "Yaparr", "The licences are in " + path);
        }
    }

    private async void OpenLog_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!await Launcher.LaunchFileInfoAsync(new FileInfo(_log.Path)))
                await Dialogs.MessageAsync(this, "Yaparr", "The log is at " + _log.Path);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            await Dialogs.MessageAsync(this, "Yaparr", "The log is at " + _log.Path);
        }
    }

    private async void OpenLogFolder_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(_log.Folder)))
                await Dialogs.MessageAsync(this, "Yaparr", "The logs are in " + _log.Folder);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            await Dialogs.MessageAsync(this, "Yaparr", "The logs are in " + _log.Folder);
        }
    }

    // Everything a bug report needs, on the clipboard in one go.
    private async void CopyDiagnostics_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null) { StatusText.Text = "Yaparr is still starting."; return; }
        StatusText.Text = "Collecting diagnostics…";
        try
        {
            var text = await DiagnosticsReport.BuildAsync(_node, _settings, _log, _data.Directory, _voice, _cts.Token);
            StatusText.Text = await Dialogs.CopyAsync(this, text)
                ? "Diagnostics copied. Paste them into your bug report: addresses and ids are shortened and keys are left out."
                : "Couldn't copy: another program is using the clipboard. Try again.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Write("could not collect diagnostics: " + ex);
            StatusText.Text = "Couldn't collect the diagnostics: " + ex.Message;
        }
    }

    // Everything about screen sharing for a bug report: the kind of desktop and the programs, what the current or last share did, and
    // the log lines about sharing and watching.
    private async void CopySharingDiagnostics_Click(object? sender, RoutedEventArgs e)
    {
        StatusText.Text = "Collecting sharing diagnostics…";
        try
        {
            var text = new System.Text.StringBuilder();
            text.AppendLine($"Yaparr {Updater.CurrentVersion}");
            text.AppendLine($"When: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
            text.AppendLine($"System: {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})");
            text.AppendLine();
            text.Append(await Yaparr.Screen.ScreenDiagnostics.BuildAsync(ct: _cts.Token));
            text.AppendLine();
            text.AppendLine("Your share");
            if (_sharer != null) text.Append(_sharer.Describe());
            else if (_lastSharingReport != null) text.AppendLine("  (it has ended; this is how it was)").Append(_lastSharingReport);
            else text.AppendLine("  You have not shared a screen since Yaparr started.");
            text.AppendLine();
            text.AppendLine("Screens you watch");
            var watchLines = _screenViews.Values.Select(w => w.Control.Figures() is { } f
                    ? f.Describe(Environment.TickCount64, f.Parent is { } parent ? _node?.GetLink(parent).ToString() : null)
                    : null)
                .Concat(_lastWatchReports).Where(l => l != null).ToList();
            foreach (var line in watchLines) text.AppendLine("  " + line);
            if (watchLines.Count == 0) text.AppendLine("  You have not watched a screen since Yaparr started.");
            text.AppendLine();
            text.AppendLine("Log lines about sharing and watching");
            var lines = _log.Tail(2000).Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, "screen|shar|portal|FFmpeg|GStreamer|stream|watch|viewer", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).TakeLast(80).ToList();
            foreach (var line in lines) text.AppendLine("  " + DiagnosticsReport.Scrub(line));
            if (lines.Count == 0) text.AppendLine("  (none)");
            StatusText.Text = await Dialogs.CopyAsync(this, DiagnosticsReport.HidePerson(text.ToString()))
                ? "Sharing diagnostics copied. Paste them into your bug report: addresses are shortened and names are left out."
                : "Couldn't copy: another program is using the clipboard. Try again.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Write("could not collect sharing diagnostics: " + ex);
            StatusText.Text = "Couldn't collect the sharing diagnostics: " + ex.Message;
        }
    }

    // Opens the bug report form on GitHub with the version and system filled in. The diagnostics are too long for a link, so they go
    // on the clipboard to be pasted into the form.
    private async void ReportProblem_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null) { StatusText.Text = "Yaparr is still starting."; return; }
        StatusText.Text = "Collecting diagnostics…";
        try
        {
            var text = await DiagnosticsReport.BuildAsync(_node, _settings, _log, _data.Directory, _voice, _cts.Token);
            bool copied = await Dialogs.CopyAsync(this, text);
            var link = Updater.IssueFormUrl("bug_report.yml", Updater.CurrentVersion.ToString(), System.Runtime.InteropServices.RuntimeInformation.OSDescription);
            if (!await Launcher.LaunchUriAsync(new Uri(link)))
            {
                await Dialogs.MessageAsync(this, "Report a problem", "Open " + link + " in a browser to report it.");
                return;
            }
            StatusText.Text = copied
                ? "The bug report is open in your browser. Paste the diagnostics (already copied) into its Diagnostics box and read them first."
                : "The bug report is open in your browser. The diagnostics could not be copied; use Settings > Diagnostics > Copy diagnostics and paste them in.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Write("could not start a problem report: " + ex);
            StatusText.Text = "Couldn't start the report: " + ex.Message;
        }
    }

    private async void About_Click(object? sender, RoutedEventArgs e) =>
        await Dialogs.MessageAsync(this, "About Yaparr", $"Yaparr {Updater.CurrentVersion}\nServerless peer-to-peer chat over the BitTorrent DHT.");

    // Whether to look for a new version when the app starts: the person's setting, and only where there is somewhere to look (not in a Flatpak, which
    // updates itself, nor in a build with no update repository). The manual check in the Help menu is not affected.
    internal static bool ShouldCheckForUpdateAtStart(bool setting, bool hasRepository) => setting && hasRepository;

    // Reads the setting (which is loaded by now), shows the checkbox where it means something, and checks at start unless it is off.
    private void SetUpUpdateCheck()
    {
        bool available = Updater.Repository is not null;
        UpdateCheckItem.IsVisible = available || Updater.IsFlatpak;
        if (Updater.IsFlatpak) UpdateCheckItem.Content = "Look for security updates when Yaparr starts";
        UpdateCheckItem.IsChecked = _settings.CheckForUpdates;
        UpdateCheckItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.CheckForUpdates = UpdateCheckItem.IsChecked == true;
            _data.SaveSettings(_settings);
        };
        if (ShouldCheckForUpdateAtStart(_settings.CheckForUpdates, available)) _ = CheckForUpdateAsync();
        else _log.Write(available ? "not looking for a new version at start (turned off in the settings)" : "not looking for a new version at start (this build does not update itself)");
        if (!available) return;
        // Yaparr is often left open for days (in the tray), so it looks again now and then, under the same setting as the check at start.
        _updateTimer.Tick += (_, _) =>
        {
            if (_settings.CheckForUpdates && !_restarting) _ = CheckForUpdateAsync();
        };
        _updateTimer.Start();
    }

    private readonly DispatcherTimer _updateTimer = new() { Interval = UpdateCheckInterval };
    internal static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);
    // A copy that asks before it updates (the MSI, a .deb) asks once a run about a version, not every few hours.
    private Version? _offeredUpdate;

    private async Task CheckForUpdateAsync(bool manual = false)
    {
        try
        {
            if (manual && Updater.Repository is null)
            {
                StatusText.Text = Updater.IsFlatpak
                    ? "Flatpak installs updates itself: use your software centre, or run \"flatpak update\"."
                    : "Updates are not available in this build.";
                return;
            }

            // A quiet check that cannot reach GitHub (offline, say) is only logged: nothing was being updated, and it looks again later.
            UpdateInfo? update;
            try { update = await Updater.CheckAsync(_cts.Token); }
            catch (Exception ex) when (!manual && ex is not OperationCanceledException)
            {
                _log.Write("could not look for a new version: " + ex.Message);
                return;
            }
            if (update is null)
            {
                if (manual) StatusText.Text = $"Yaparr {Updater.CurrentVersion} is up to date.";
                return;
            }

            if (update.SecurityLevel is { } level) NoteSecurityLevel(level);

            // Velopack installs get the update ready in the background and say so, instead of asking first (MainWindow.UpdateReady.cs).
            if (Updater.IsVelopack)
            {
                await GetUpdateReadyAsync(update, manual);
                return;
            }

            if (!manual && _offeredUpdate == update.Version) return;
            _offeredUpdate = update.Version;
            var answer = await UpdateDialog.AskAsync(this, update.Version, Updater.CurrentVersion, update.Notes);
            if (!answer) return;

            // A hundred megabytes is a while: show how far it is, and let it be cancelled.
            var size = update.Size > 0 ? $" ({update.Size / 1_048_576} MB)" : "";
            var (path, error) = await DownloadDialog.RunAsync(this, $"Getting Yaparr {update.Version}",
                $"Downloading Yaparr {update.Version}{size}. It is installed when the download is done.",
                async (progress, ct) => await Updater.DownloadAsync(update, ct, progress));
            if (path == null)
            {
                if (error != null) throw new InvalidOperationException(error);
                StatusText.Text = "The update was cancelled.";
                return;
            }
            if (!await Updater.InstallAsync(path, update.Sha256!, _cts.Token))
            {
                StatusText.Text = "The update was not installed.";
                return;
            }
            // Windows: the installer is already open and the app ends here. Linux: a helper waits for the app to end, installs, and starts it again.
            _quitting = true;
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Write("update failed: " + ex);
            StatusText.Text = "Update failed: " + ex.Message;
            if (manual) await Dialogs.MessageAsync(this, "Update failed", ex.Message);
        }
    }

    // Says what stopped the start, and ends. The app is only half there, so it does not close the usual way, which would save what was never loaded.
    private async Task StartupFailedAsync(Exception error)
    {
        var args = Environment.GetCommandLineArgs();
        var at = Array.IndexOf(args, "--data");
        var directory = at >= 0 && at + 1 < args.Length ? args[at + 1] : AppData.DefaultDirectory;
        try
        {
            _log?.Write("could not start: " + error, important: true);
            var told = StartupFailure.Describe(error, directory);
            if (StartupFailure.FilesCannotBeOpened(error) && Directory.Exists(directory))
            {
                // The one thing that can be done from here, and it deletes nothing.
                var choice = await Dialogs.ChoiceAsync(this, "Yaparr could not start", told + "\n\nIf you cannot get them opened again, Yaparr can move the folder aside under a new name (nothing is deleted) and start as new, and you then restore a backup or link this device to your account.",
                    "Move it aside", "Close");
                if (choice == "Move it aside")
                {
                    try
                    {
                        _log?.Write("moving the unreadable data folder aside", important: true);   // before: a line written after would make the old folder again
                        Program.ReleaseProfileLock();
                        var moved = StartupFailure.MoveAside(directory);
                        await Dialogs.MessageAsync(this, "Moved aside", $"The old files are now in:\n\n{moved}\n\nStart Yaparr again to begin as new, and restore a backup or link this device to your account.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        await Dialogs.MessageAsync(this, "Could not move it", ex.Message + "\n\nClose every program that has files in the folder open, or move it yourself:\n\n" + directory);
                    }
                }
            }
            else await Dialogs.MessageAsync(this, "Yaparr could not start", told);
        }
        finally { Environment.Exit(1); }
    }

    private async Task StartAsync()
    {
        var args = Environment.GetCommandLineArgs();
        string? Arg(string flag) => Array.IndexOf(args, flag) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

        var dataArg = Arg("--data");
        if (dataArg == null) AppData.MigrateLegacyDefault();
        // On Linux the secrets are sealed with a key from the system keyring. Off this thread: the desktop may ask for the keyring's password.
        var dataDirectory = dataArg ?? AppData.DefaultDirectory;
        var keyringNotes = new List<string>();
        await Task.Run(() => Yaparr.Identity.SecretStore.StartKeyring(dataDirectory, keyringNotes.Add));
        _data = new AppData(dataDirectory);
        _data.CompleteLogOut();     // a log out asked for before the restart: remove the profile, and this start is a first start
        if (Yaparr.Identity.AppLock.IsLocked(_data.Directory))
        {
            HideSplash();
            ListenForOtherCopies();
            if (!await LockDialog.UnlockAsync(this, _data.Directory)) { Close(); return; }
        }
        var checkedFiles = ProfileCheck.Run(_data);     // before anything reads them
        _settings = _data.LoadSettings();
        _vpn = new VpnController(_data, _settings, () => _node);
        _log = new FileLog(Path.Combine(_data.Directory, "logs"), legacyFile: Path.Combine(_data.Directory, "yaparr.log"));
        _callQuality = new CallQualityLog(() => _voice, () => _sharer, () => _node, () => _screenViews.Values.Select(w => w.Control), _log, () => _sharer != null ? (SharePreview.DecoderCpu, SharePreview.DecoderKind) : null);
        var crash = CrashLog.Attach(_log, _log.Folder);
        _log.Write($"Yaparr {Updater.CurrentVersion} starting");
        foreach (var line in keyringNotes) _log.Write(line, important: true);
        foreach (var line in checkedFiles.Log) _log.Write("startup check: " + line, important: true);
        Updater.Log = _log.Write;
        SetUpAppearance();
        SetUpNotifications();
        SetUpLinkPreviews();
        SetUpTyping();
        SetUpRelaying();
        SetUpSecurity();
        ShowLockState();
        SetUpTray();
        SetUpLogReports(crash.LastRunCrashed);
        VoiceView.Attach(_settings, OnVoiceSettingChanged, () => _voice?.InputLevel);
        NetworkView.Attach(() => _node);
        HealthView.Attach(() => _node, () => _voice, ShowSettings);
        VpnPanel.Attach(_vpn);
        TurnPanel.Attach(() => _node, Path.Combine(_data.Directory, "network.json"));
        SetUpReplies();
        SetUpEmojiTyping();
        SetUpUpdateCheck();
        SetUpSidebar();
        WireReading();
        SetUpShortcuts();
        if (checkedFiles.Message is { } repaired) await Dialogs.MessageAsync(this, "Yaparr checked its files", repaired);

        if (Arg("--name") == null && _settings.DisplayName == null && !_data.HasIdentity) await OfferLinkAsync();
        if (_restarting) return;

        var name = Arg("--name") ?? _settings.DisplayName
                   ?? await PromptDialog.AskAsync(this, "The name others see next to your messages. You can change it later in your profile.", Environment.UserName, title: "Choose your name");
        if (string.IsNullOrWhiteSpace(name)) { Close(); return; }
        _settings.DisplayName = name;
        _data.SaveSettings(_settings);

        var identity = _identity = _data.LoadOrCreateIdentity();
        var traversal = TraversalOptions.Load(Path.Combine(_data.Directory, "network.json"));
        // Message history is kept sealed; the key lives in a file of its own that is sealed to this Windows user.
        var historyCipher = HistoryCipher.LoadOrCreate(Path.Combine(_data.Directory, "history.key"));
        _historyStore?.Dispose();
        _node = new ChatNode(new ChatNodeOptions
        {
            DisplayName = name,
            TypingIndicators = _settings.TypingIndicators,
            RelayForOthers = _settings.RelayForOthers,
            RelayForFriends = _settings.RelayForFriends,
            HistoryCipher = historyCipher,
            BlockedPeers = _settings.BlockedPeers.Select(b => new PeerId(b.Id)).ToList(),
            Identity = identity,
            AccountStatePath = _data.AccountStatePath,
            AvatarDirectory = _data.AvatarDirectory,
            AccountEntries = _linkedEntries,
            HistoryStore = _historyStore = _data.OpenHistoryStore(historyCipher, _log.Write),
            DirectHistoryDirectory = Path.Combine(_data.Directory, "direct"),
            Traversal = traversal,
            UploadTestUrl = ChatNodeOptions.CloudflareUploadTest,
            AttachmentDirectory = Path.Combine(_data.Directory, "attachments"),
            FilesDirectory = Path.Combine(_data.Directory, "files"),
            SoundboardDirectory = Path.Combine(_data.Directory, "soundboards"),
            DeliveryPath = Path.Combine(_data.Directory, "delivery.dat"),
            RolesDirectory = Path.Combine(_data.Directory, "roles"),
            EnableLocalDiscovery = traversal.LocalDiscovery,
            PeerCachePath = Path.Combine(_data.Directory, "peers.json"),
            // A phone that is not connected is asked to look when a message is sent to it (see PushManager on the phone): the phone gave its wake address to the people in its rooms.
            WakePeersPath = Path.Combine(_data.Directory, "wake-peers.json"),
            WakePeer = address => PushClient.WakeAsync(address),
            ClockOffsetsPath = Path.Combine(_data.Directory, "clocks.json"),
            Dht = new Yaparr.Discovery.Dht.DhtOptions { NodeCachePath = Path.Combine(_data.Directory, "dht-nodes.txt") },
            Vpn = _vpn.LoadConfigIfEnabled(),
            Log = line => { _log.Write(line); _reports?.Observe(line, inCall: _voice != null); },
        });
        _node.AllowRemoteVoiceControl = _settings.AllowRemoteVoiceControl;
        Yaparr.Plugins.BuiltInPlugins.Register(_node);
        _node.NetworkStatusChanged += _ => UI(UpdateStatus);
        _node.GatewayStateChanged += _ => UI(UpdateStatus);
        // A network that does not let UDP out: signed in to Yaparr Cloud, messages go through its gateway (if the person allows it).
        _ = new GatewayFallback(_node, () => GatewayFallback.AccountOf(_data.LoadBackupServer()), () => _settings.GatewayWhenUdpBlocked, _log.Write);
        _node.AttachmentChanged += update => UI(() => OnAttachmentChanged(update));
        _node.FileTransferChanged += progress => UI(() => OnFileTransferChanged(progress));
        var emojiNode = _node;
        EmojiPictures.Reader = hash => emojiNode.ReadAttachment(hash);
        WireActivityPictures(emojiNode);
        if (OperatingSystem.IsWindows()) Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _linkTimer.Tick += (_, _) => { RefreshPeers(); WatchConnection(); SaveMarks(); TouchThisDevice(DateTimeOffset.UtcNow); };
        SetUpConnectionWatch();
        _node.NetworkChanged += () => _call.NetworkChanged(Environment.TickCount64);
        _linkTimer.Start();
        _node.VpnStateChanged += _ => UI(UpdateStatus);
        _node.BlockChanged += (id, blocked) => UI(() => OnBlockChanged(id, blocked));
        _node.PeerRenamed += p => UI(() => OnPeerRenamed(p));
        _node.AvatarChanged += account => UI(() => OnAvatarChanged(account));
        _node.ProfileChanged += account => UI(() => OnProfileChanged(account));
        _node.StatusSeen += _ => UI(() => RefreshPeers());
        _node.StatusChanged += () => UI(ShowOwnProfile);
        _node.SettingChanged += (_, _) => UI(ShowOwnProfile);
        AvatarPictures.Source = account => _node?.AvatarOf(new PeerId(account));
        _node.AccountLearned += _ => UI(ClaimOwnMessages);
        _node.SyncedRoomChanged += OnSyncedRoomChanged;
        _node.PinsChanged += () => UI(RefreshPins);
        StartSettingsSync(_node);
        _node.DisplayNameChanged += OnDisplayNameChanged;
        _node.RemovedFromAccount += () => UI(ShowRemovedFromAccount);
        _node.PeerConnected += p => UI(() => { Remember(p); RefreshPeers(); UpdateStatus(); });
        _node.PeerDisconnected += p => UI(() => { Remember(p); RefreshPeers(p.Account); UpdateStatus(); });
        _node.IncomingDirectChat += chat => _ = AddDirect(chat);
        _node.DirectChatDeleted += OnDirectChatDeleted;
        SetUpReadReceipts(_node);

        ShowOwnName(name);
        ShowOwnProfile();
        ReconcileFromAccount();
        _node.Start();
        ReportDecodableFormats();
        if (_node.IsRemovedFromAccount) ShowRemovedFromAccount();
        StartSyncIndicator();
        StartLinks();
        UpdateStatus();
        RefreshPeers();
        var directs = _node.StoredDirectChats.Select(AddDirect).ToList();

        // Opening each room as it comes back is not reading it: what was unread when the app was closed stays unread.
        _restoringRooms = true;
        try
        {
            foreach (var priv in _settings.PrivateRooms.ToList())
            {
                try { await JoinKeyedRoomAsync(priv.Label, RoomKey.Parse(priv.Key), persist: false); }
                catch (FormatException) { }
            }
        }
        finally { _restoringRooms = false; }
        // The chats load beside the rooms; the one that was open last time may be among them, so they get a moment to arrive (not long: the
        // window is waiting behind the loading screen).
        await Task.WhenAny(Task.WhenAll(directs), Task.Delay(3000));
        RestoreConversation();
        // The room that ends up on show is the one being looked at.
        _selected?.Opened();
        MarkShownRead(_selected);
        NoRoomsHint.IsVisible = _roomItems.Count == 0;
        HideSplash();
        if (!_settings.ConnectionGuideShown) await ShowConnectionGuideAsync();
        _linksReady = true;
        await HandleWaitingLinksAsync();
    }

    private void Shutdown()
    {
        _linkTimer.Stop();
        MarkShownRead(_selected);
        SaveMarks();
        if (OperatingSystem.IsWindows()) Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _closing = true;
        _reports?.Note(LogTrigger.AppClosed);
        LeaveVoiceCore();
        CloseScreens();
        SendReportsOnClose();
        _cts.Cancel();
        _links?.Dispose();
        var node = _node;
        _node = null;
        node?.Dispose();
        _historyStore?.Dispose();
        _historyStore = null;
    }

    private static void UI(Action action) => Dispatcher.UIThread.Post(action);

    private bool _splashGone;

    // The loading screen goes once the window has its rooms: it fades, then stops taking the pointer. A second call does nothing.
    private void HideSplash()
    {
        if (_splashGone) return;
        _splashGone = true;
        Splash.IsHitTestVisible = false;
        // A frame for the list to lay itself out under the cover, then the fade.
        Dispatcher.UIThread.Post(() =>
        {
            Splash.Opacity = 0;
            DispatcherTimer.RunOnce(() => Splash.IsVisible = false, TimeSpan.FromMilliseconds(260));
        }, DispatcherPriority.Background);
    }

    private void UpdateStatus()
    {
        if (_node == null) return;
        WatchConnection();
        int peers = _node.ConnectedPeers.Count;
        var vpn = _node.VpnState;
        var network = _node.NetworkStatus != NetworkStatus.Unknown ? _node.NetworkStatus.Describe() : null;

        // Yaparr Cloud acting as the gateway (the network blocks UDP): said at the top of Settings > Network, and in the tooltip of the network icon.
        var gateway = _node.GatewayState;
        // It carries messages and voice, not video: the share and watch buttons are greyed, and a share or watch under way is ended.
        if (ScreenGate.Instance.Update(gateway) && ScreenGate.Instance.Blocked)
        {
            if (_sharer != null) { StatusText.Text = ScreenGate.Why; StopSharingCore(); }
            if (_camera != null) { StatusText.Text = ScreenGate.Why; StopCamera(); }
            StopAllCameraTiles();
            if (_film != null) { StatusText.Text = ScreenGate.Why; StopFilm(); }
            StopAllWatches();
        }
        foreach (var conversation in _conversations) conversation.RefreshShareTip();
        var gatewayNote = ChatNode.GatewayNote(gateway);
        GatewayBanner.IsVisible = gatewayNote != null;
        GatewayBannerTitle.Text = gateway == Yaparr.Vpn.VpnState.Connected ? "Yaparr Cloud is acting as your gateway" : "Connecting to Yaparr Cloud\u2026";
        GatewayBannerText.Text = gatewayNote ?? "";
        GatewayBanner.BorderBrush = StatusBrush(gateway == Yaparr.Vpn.VpnState.Connected ? "Good" : "Warn");

        // Green when it is working, orange when it is not yet or only partly, grey when there is nothing to say.
        PeersCount.Text = peers.ToString();
        PeersIcon.Foreground = StatusBrush(peers > 0 ? "Good" : "Warn");
        ToolTip.SetTip(PeersIcon, peers == 0
            ? "No peers connected. Looking for peers; the first search can take a while."
            : $"{peers} peer{(peers == 1 ? "" : "s")} connected");

        NetworkIcon.Foreground = StatusBrush(network == null ? "Muted" : _node.NetworkStatus.Reachable ? "Good" : "Warn");
        ToolTip.SetTip(NetworkIcon, $"UDP port {_node.LocalPort}\n" + (network ?? "Checking the network…")
            + (network != null && !_node.NetworkStatus.Reachable ? "\nOther people may not be able to connect to you directly." : "")
            + (gatewayNote != null ? "\n" + gatewayNote : ""));

        VpnIcon.Foreground = StatusBrush(vpn switch
        {
            Yaparr.Vpn.VpnState.Connected => "Good",
            Yaparr.Vpn.VpnState.Connecting => "Warn",
            _ => "Muted",
        });
        ToolTip.SetTip(VpnIcon, "VPN: " + vpn switch
        {
            Yaparr.Vpn.VpnState.Connected => "connected",
            Yaparr.Vpn.VpnState.Connecting => "connecting…",
            _ => "off",
        });
    }

    // A colour of the current theme, by the name it has in App.axaml.
    private Avalonia.Media.IBrush StatusBrush(string key) =>
        Avalonia.Application.Current is { } app && app.TryGetResource(key, ActualThemeVariant, out var found) && found is Avalonia.Media.IBrush brush ? brush : Avalonia.Media.Brushes.Gray;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) _node?.NotifyNetworkChanged();
    }

    // The VPN, the TURN relay and the connection check are sections of the settings (the connection guide opens them there).
    private void Vpn_Click(object? sender, RoutedEventArgs e) => ShowSettings("vpn");

    private void Turn_Click(object? sender, RoutedEventArgs e) => ShowSettings("turn");

    private async void CreateRoom_Click(object? sender, RoutedEventArgs e)
    {
        var label = await PromptDialog.AskAsync(this, "A name for the room. Only you see this name; you can change it later.", "Room", title: "New room");
        if (string.IsNullOrWhiteSpace(label)) return;
        // The invite names you as the owner, which is how everyone in the room knows who may appoint admins.
        if (_node == null) return;
        await JoinKeyedRoomAsync(label, RoomKey.Generate(_node.AccountId), persist: true, created: true);
    }

    private async void JoinRoom_Click(object? sender, RoutedEventArgs e)
    {
        var initial = await ClipboardInviteAsync() ?? "";
        RoomKey key;
        while (true)
        {
            var invite = await PromptDialog.AskAsync(this, "Paste the invite you were sent:", initial);
            if (string.IsNullOrWhiteSpace(invite)) return;
            try { key = ParseInvite(invite); break; }
            catch (FormatException)
            {
                await Dialogs.MessageAsync(this, "Yaparr", "That doesn't look like a valid invite. Check that you copied all of it.");
                initial = invite;
            }
        }

        await JoinWithKeyAsync(key, fromLink: false);
    }

    private const string PrivatePrefix = "";

    private void RetryMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is { Retry: { } retry } && MessageList.SelectedItem is MessageVm { CanRetry: true, Id: { } id }) retry(id);
    }

    // Everyone the message was for, however many, and who has confirmed it (the tooltip names only so many).
    private async void DeliveryDetails_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is MessageVm { Recipients.Count: > 0 } message) await DeliveryDialog.ShowAsync(this, message.Recipients);
    }

    private async void ConnectionGuide_Click(object? sender, RoutedEventArgs e) => await ShowConnectionGuideAsync();

    private void CheckNetwork_Click(object? sender, RoutedEventArgs e) => ShowSettings("network");

    // The name only this person sees for a room (a label kept in the settings); the room's own name and key do not change.
    private void RenameRoom(ConversationVm conv, string label)
    {
        label = label.Trim();
        if (label.Length == 0 || label == RoomLabel(conv)) return;

        conv.Title = PrivatePrefix + label;
        HeaderText.Text = conv.Name;
        if (_settings.PrivateRooms.FirstOrDefault(r => SameRoom(r.Key, conv.Invite)) is { } saved)
        {
            saved.Label = label;
            _data.SaveSettings(_settings);
        }
    }

    // By the room: the saved key and the one on show can differ for a while after the owner replaces it.
    private static bool SameRoom(string saved, string? shown) => shown != null && (saved == shown || RoomIdOf(saved) is { } id && id == RoomIdOf(shown));

    private static string RoomLabel(ConversationVm conv) => conv.Title.StartsWith(PrivatePrefix) ? conv.Title[PrivatePrefix.Length..] : conv.Title;

    private async void LeaveRoom_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is not { IsRoom: true } conv) return;
        var what = conv.IsGroup ? "group chat" : "room";
        var answer = await Dialogs.ConfirmAsync(this, conv.IsGroup ? "Leave group chat" : "Leave room",
            $"Leave the {what} \"{conv.Title}\"? You will stop receiving its messages. To come back you need an invitation again.");
        if (!answer) return;

        await LeaveConversationAsync(conv);
        StatusText.Text = $"Left {conv.Title}.";
    }

    private async Task LeaveConversationAsync(ConversationVm conv)
    {
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room != null)
        {
            await room.LeaveAsync();
            _roomConversations.Remove(room);
        }
        _conversations.Remove(conv);
        if (_settings.PrivateRooms.RemoveAll(r => SameRoom(r.Key, conv.Invite)) > 0) _data.SaveSettings(_settings);
        RefreshPeers();
    }

    private async Task<string?> ClipboardInviteAsync()
    {
        var text = await Dialogs.ClipboardTextAsync(this);
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            ParseInvite(text);
            return text;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // created: the room was just made here, so its owner writes its start record (what makes the end of its history known for sure).
    private async Task JoinKeyedRoomAsync(string label, RoomKey key, bool persist, bool created = false, bool group = false, bool call = false)
    {
        if (_node == null) return;
        var room = await _node.JoinRoomAsync(key, label);
        if (created) room.RecordStart();
        if (persist)
        {
            _settings.PrivateRooms.Add(new PrivateRoomSetting { Label = label, Key = key.ToString() });
            _data.SaveSettings(_settings);
        }
        var conv = AddRoom(room, PrivatePrefix + label, invite: key.ToString());
        if (call) return;   // a call is a room for one conversation: it has nothing to explain
        if (group) { conv.Add(MessageVm.System(created ? "A group chat. The people you picked were sent an invitation and join when they accept. Anyone here can invite more people from the People panel." : "You joined this group chat.")); return; }
        if (persist) conv.Add(MessageVm.System("Share the invite with the people you want in this room: Copy invite, in the People panel or under ⋯ at the top, puts it on the clipboard. Anyone who has it can join."));
        if (persist && key.Owner != null && key.Owner == _node.AccountId)
            conv.Add(MessageVm.System("You own this room, and that cannot be handed over or taken back. If a computer or phone you use Yaparr on is lost or stolen, whoever has it can act as you here, including appointing admins. If that happens, make a new room."));
    }

    private ConversationVm AddRoom(ChatRoom room, string title, string? invite)
    {
        if (_roomConversations.TryGetValue(room, out var existing)) { SelectConversation(existing); return existing; }

        ConversationVm conv = null!;
        // A message goes to the text channel on show; the first one needs no channel named.
        conv = new ConversationVm(title, isRoom: true,
            text => conv.CurrentChannel == RoomChannels.DefaultText ? room.SendAsync(text) : room.SendAsync(text, conv.CurrentChannel),
            room.Retry) { Invite = invite, RoomId = room.RoomId };
        conv.TimerLoad = channel => DisappearPrefs.Get(_settings, DisappearPrefs.RoomKey(room.RoomId, channel));
        conv.TimerSave = (channel, timer) => { if (DisappearPrefs.Set(_settings, DisappearPrefs.RoomKey(room.RoomId, channel), timer)) SaveChannelPrefs(); };
        _roomConversations[room] = conv;
        room.DeliveryChanged += s => UI(() => conv.ApplyDelivery(s, room.GetDeliveryDetails(s.MessageId)));

        room.MessageReceived += m => UI(() => OnMessage(conv, ToVm(m), announce: !m.IsCatchUp));
        room.ReactionsChanged += _ => UI(() => ScheduleReactions(conv));
        room.ActivityChanged += key => UI(() => RefreshActivity(conv, key));
        room.MessageEdited += key => UI(() =>
        {
            if (conv.FindByKey(key) is { } shown && room.GetMessage(key) is { Edited: true } edited) shown.ApplyEdit(edited.Parts.Body);
        });
        WireReactions(conv, room.GetReactions, (key, emoji, on, channel) => room.SendReactionAsync(key, emoji, on, channel),
            (key, custom, on, channel) => room.SendReactionAsync(key, custom, on, channel));
        room.TypingChanged += () => UI(() => ShowTyping(conv, room));
        room.VoiceChanged += () => UI(() => RefreshVoice(conv, room));
        // Another of your devices (the phone) ordered this call: the buttons follow what the session now is, or the call is left the way it is when you leave by hand.
        room.VoiceControlled += (_, command) => UI(() =>
        {
            if (_voiceConv != conv) return;
            switch (command)
            {
                case CallCommand.Mute when _voice != null: conv.Muted = _voice.Muted; break;
                case CallCommand.Deafen when _voice != null: conv.Deafened = _voice.Deafened; break;
                case CallCommand.Leave:
                    LeaveVoiceCore();
                    StatusText.Text = "You left voice from another of your devices.";
                    break;
            }
        });
        // Another of your devices set how loud someone is for this call: the slider follows, which also keeps it for that person (see OnPersonVolumeEdited).
        room.VoiceMixChanged += person => UI(() =>
        {
            if (_voiceConv != conv || _voice == null) return;
            if (conv.VoiceMembers.FirstOrDefault(m => m.Id == person.Value) is { } member)
                member.Volume = Math.Round(_voice.GetVolume(person) * 100);
        });
        // Another of your devices asked for this call to move to another voice channel: it is joined the way a click would.
        room.VoiceSwitchRequested += (_, channel) => UI(() =>
        {
            if (_voiceConv == conv) JoinVoiceIn(conv, room, channel);
        });
        room.VoiceTakenOver += _ => UI(() =>
        {
            if (_voiceConv == conv) LeaveVoiceCore();
            StatusText.Text = "You joined voice on another of your devices, so you left it here.";
        });
        // The owner took you out of voice, or out of the room, without banning you (see ChatRoom.KickFromVoice and RemoveFromRoom).
        room.VoiceKicked += () => UI(() =>
        {
            if (_voiceConv == conv) LeaveVoiceCore();
            StatusText.Text = $"The owner of \"{conv.Title}\" took you out of voice. You can join again whenever you like.";
        });
        room.RemovedFromRoom += () => UI(() => _ = OnRemovedFromRoomAsync(conv));
        PrimeShareCues(conv, room);
        room.MediaGroupsChanged += () => UI(() => RefreshShares(conv, room));
        room.MemberRenamed += p => UI(() => { Remember(p); RefreshPeers(); });
        room.MemberJoined += p => UI(() => { Remember(p); RefreshPeers(); });
        room.MemberLeft += p => UI(() => { Remember(p); RefreshPeers(p.Account); });
        room.RolesChanged += () => UI(() => { RefreshPeers(); RefreshMembers(); });
        room.ChannelsChanged += () => UI(() => RefreshChannels(conv, room));
        room.SecretChanged += (before, after) => UI(() => OnSecretChanged(conv, before, after));
        conv.EarlierSource = (channel, beforeKey, _) => ReadEarlierAsync(room, channel, beforeKey);
        conv.AskOthersForEarlier = (channel, key, _) => room.RequestEarlierHistory(channel, key);
        conv.StartIsHeld = () => room.StartedAt != null;
        // What the others sent is kept: it is read the same way, the next time the list is at its top (or now, if it is).
        room.EarlierHistoryReceived += () => UI(() => { conv.NoteEarlierArrived(); RefreshReactions(conv); if (_selected == conv) MaybeLoadEarlier(); });
        room.ModerationChanged += () => UI(() => { conv.Reload(room.GetHistory().Select(ToVm).ToList(), room.WhichAreShown); RefreshReactions(conv); RefreshPeers(); RefreshMembers(); if (_selected == conv) UpdateCanWrite(); });
        // History taken in from the account's kept copy (or messages it removed): the window is read again.
        room.HistoryChanged += () => UI(() => { conv.Reload(room.GetHistory().Select(ToVm).ToList(), room.WhichAreShown); RefreshReactions(conv); });

        if (_settings.RoomChannels.TryGetValue(room.RoomId, out var wantedChannel)) conv.PendingChannel = wantedChannel;
        RefreshChannels(conv, room);
        // What came while the app was shut counts as unread when it is newer than what was seen.
        foreach (var m in room.GetHistory())
        {
            var vm = ToVm(m);
            conv.Add(vm);
            CountIfUnread(conv, room, vm);
        }
        RefreshReactions(conv);
        conv.IsGroup = GroupChats.Is(_settings, room.RoomId);
        _conversations.Add(conv);
        RefreshPins();
        SelectConversation(conv);
        RefreshPeers();
        return conv;
    }

    private void Remember(PeerInfo peer)
    {
        if (_node == null || _node.IsMyDevice(peer.Id)) return;
        var known = _settings.KnownPeers.FirstOrDefault(k => k.Id == peer.Account.Value);
        if (known == null)
        {
            _settings.KnownPeers.Add(new KnownPeer { Id = peer.Account.Value, Name = peer.DisplayName, LastSeen = DateTimeOffset.Now });
            _data.SaveSettings(_settings);
        }
        else if (known.Name != peer.DisplayName)
        {
            known.Name = peer.DisplayName;
            _data.SaveSettings(_settings);
        }
    }

    // Over the open chat: who in it has not updated, so what is sent to them is not safe against a future quantum computer, and whose key has changed.
    private void ShowNotUpdated()
    {
        NotUpdated? who = null;
        IReadOnlyList<ChangedKey> changed = Array.Empty<ChangedKey>();
        if (_node != null && _selected != null)
        {
            if (_selected.IsRoom)
            {
                var room = _roomConversations.FirstOrDefault(kv => kv.Value == _selected).Key;
                if (room != null) (who, changed) = (_node.GetNotUpdated(room), _node.GetChangedKeys(room));
            }
            else
            {
                var direct = _directConversations.FirstOrDefault(kv => kv.Value == _selected);
                if (direct.Value != null)
                {
                    var chat = _node.GetDirectChat(direct.Key);
                    (who, changed) = (_node.GetNotUpdated(chat), _node.GetChangedKeys(chat));
                }
            }
        }
        var text = who == null ? null : NotUpdatedNotice.Text(who);
        NotUpdatedText.Text = text ?? "";
        NotUpdatedBanner.IsVisible = text != null;

        _changedKey = changed.FirstOrDefault();
        ChangedKeyText.Text = ChangedKeyNotice.Text(changed) ?? "";
        TrustKeyButton.Content = ChangedKeyNotice.Button;
        ChangedKeyBanner.IsVisible = _changedKey != null;
    }

    private ChangedKey? _changedKey;   // the one the banner names

    private async void TrustKey_Click(object? sender, RoutedEventArgs e)
    {
        if (_node is not { } node || _changedKey is not { } who) return;
        if (!await Dialogs.ConfirmAsync(this, ChangedKeyNotice.Button, ChangedKeyNotice.Question(who), yes: ChangedKeyNotice.Button, no: "Cancel")) return;
        if (node.TrustNewPostQuantumKey(who.Account)) _log.Write($"trusted the new post-quantum key of {who.Account.Short}");
        ShowNotUpdated();
    }

    private bool _peopleMenuOpen, _peopleStale;

    private void RefreshPeers(PeerId? gone = null)
    {
        if (_node == null) return;
        ShowNotUpdated();

        // One entry per person, however many devices they are on; your own other devices are not listed.
        var live = new Dictionary<string, PeerInfo>();
        void Add(PeerInfo p)
        {
            if (_node.IsMyDevice(p.Id)) return;
            if (!live.TryGetValue(p.Account.Value, out var seen) || (seen.IsRelayed && !p.IsRelayed)) live[p.Account.Value] = p;
        }
        foreach (var p in _node.ConnectedPeers) Add(p);
        foreach (var room in _roomConversations.Keys)
            foreach (var p in room.Members) Add(p);
        if (gone is { } g && !_node.ConnectedPeers.Any(c => c.Account == g)) live.Remove(g.Value);

        var now = DateTimeOffset.Now;
        bool changed = false;
        foreach (var known in _settings.KnownPeers)
        {
            if (live.ContainsKey(known.Id))
            {
                known.LastSeen = now;
                // What they say about themselves while connected is kept, so the list can say it when they are away.
                bool cloud = _node.UsesCloud(new PeerId(known.Id));
                if (known.Cloud != cloud) { known.Cloud = cloud; changed = true; }
            }
        }
        if (gone is { } left && _settings.KnownPeers.FirstOrDefault(k => k.Id == left.Value) is { } k2)
        {
            k2.LastSeen = now;
            changed = true;
        }
        if (changed) _data.SaveSettings(_settings);

        var blocked = _settings.BlockedPeers.Select(b => b.Id).ToHashSet();

        // A direct chat shows whether its person is connected now (Notes to self is you, and a blocked person shows nothing).
        foreach (var conv in _directConversations.Values)
            conv.IsOnline = !conv.IsNotes && conv.PeerId is { } peer && live.ContainsKey(peer) && !blocked.Contains(peer);

        // The list is the people of the room that is open. For a direct chat there is no list, and the panel is closed (the friends take its place).
        var open = SelectedRoom;
        PeoplePanel.IsVisible = open != null;
        RefreshFriendsPanel();
        UpdateSidebarPlaylist(open);
        if (open == null)
        {
            PeopleList.ItemsSource = null;
            PeopleCount.Text = "";
            PeopleEmpty.IsVisible = false;
            RefreshMembers();
            return;
        }

        // One entry per person, however many devices they are on; your own other devices are not listed.
        var here = new Dictionary<string, PeerInfo>();
        foreach (var p in open.Members)
        {
            if (_node.IsMyDevice(p.Id)) continue;
            if (!here.TryGetValue(p.Account.Value, out var seen) || (seen.IsRelayed && !p.IsRelayed)) here[p.Account.Value] = p;
        }
        if (gone is { } away && !_node.ConnectedPeers.Any(c => c.Account == away)) here.Remove(away.Value);

        // Roles belong to a room, so the list shows them for the room that is open.
        RoomRole RoleOf(string id) => open.RoleOf(new PeerId(id));
        var seenHere = open.People;
        var online = here.Values.Where(p => !blocked.Contains(p.Account.Value))
            .Select(p => new PeerVm(p.Account.Value, p.DisplayName, true, now, p.IsRelayed, _node.GetLink(p.Account), Role: RoleOf(p.Account.Value), BannedHere: open.IsBanned(p.Account)));
        // Someone who has not been on for two weeks is no longer listed (see PeopleListRules); the owner and the admins stay.
        var offline = seenHere
            .Where(k => !here.ContainsKey(k.Account.Value) && !blocked.Contains(k.Account.Value) && PeopleListRules.ShowsInList(false, k.LastSeen, now, RoleOf(k.Account.Value)))
            .Select(k => new PeerVm(k.Account.Value, string.IsNullOrWhiteSpace(k.Name) ? k.Account.Value[..8] : k.Name, false, k.LastSeen, false, _node.GetLink(k.Account), Role: RoleOf(k.Account.Value), BannedHere: open.IsBanned(k.Account),
                KnownCloud: _settings.KnownPeers.FirstOrDefault(x => x.Id == k.Account.Value)?.Cloud == true));
        // Someone you blocked stays in the list of the rooms you met them in, marked as blocked, so that they can be unblocked.
        var metHere = seenHere.Select(k => k.Account.Value).ToHashSet();
        var shut = _settings.BlockedPeers.Where(b => metHere.Contains(b.Id))
            .Select(b => new PeerVm(b.Id, string.IsNullOrWhiteSpace(b.Name) ? b.Id[..8] : b.Name, false, b.LastSeen, Blocked: true));
        // Someone banned here whom this device never met still needs a line, so that they can be unbanned.
        var listed = online.Concat(offline).Select(p => p.Id).ToHashSet();
        var banned = open.Banned.Where(b => !listed.Contains(b.Account.Value) && !blocked.Contains(b.Account.Value))
            .Select(b => new PeerVm(b.Account.Value, b.Name, false, now, BannedHere: true));
        var people = online.Concat(offline).Concat(banned).Concat(shut)
            .Select(p => p.Blocked ? p : p with { Security = _node.GetPersonSecurity(new PeerId(p.Id)), Status = p.Online ? _node.StatusOf(new PeerId(p.Id)) : null, Profile = _node.ProfileOf(new PeerId(p.Id)) })
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (_peopleMenuOpen) { _peopleStale = true; return; }
        // The person picked stays picked when the list is rebuilt.
        var picked = (PeopleList.SelectedItem as PeerVm)?.Id;
        PeopleList.ItemsSource = people;
        if (picked != null) PeopleList.SelectedItem = people.FirstOrDefault(p => p.Id == picked);
        PeopleCount.Text = $"{people.Count(p => p.Online)} online";
        PeopleEmpty.IsVisible = people.Count == 0;
        PeopleInviteButton.IsVisible = _selected?.Invite != null;
        RefreshMembers();
    }

    private async void DirectChat_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null) return;
        var text = await PromptDialog.AskAsync(this, "Peer ID of the person to chat with (64 characters; they can copy it from their app):");
        if (string.IsNullOrWhiteSpace(text)) return;
        if (DeepLink.Parse(text) is { Kind: DeepLinkKind.Chat } link) text = link.Value;
        text = text.Trim().ToLowerInvariant();
        if (text.Length != 64 || !text.All(Uri.IsHexDigit)) { await Dialogs.MessageAsync(this, "Yaparr", "A peer ID is 64 hex characters."); return; }
        if (text == _node.AccountId.Value || text == _node.Id.Value) { await Dialogs.MessageAsync(this, "Yaparr", "That's your own ID."); return; }

        await OpenDirectAsync(new PeerId(text));
    }

    private async void DirectChatPerson_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null || PeopleList.SelectedItem is not PeerVm person) return;
        await OpenDirectAsync(new PeerId(person.Id));
    }

    private async Task OpenDirectAsync(PeerId id)
    {
        if (_node == null) return;
        StatusText.Text = $"Looking for {id.Short}… this can take a minute if they just came online.";
        try
        {
            var chat = await _node.OpenDirectChatAsync(id, _cts.Token);
            await AddDirect(chat);
            UpdateStatus();
        }
        catch (OperationCanceledException) { }
    }

    private Task AddDirect(DirectChat chat)
    {
        var tcs = new TaskCompletionSource();
        ConversationVm conv;
        lock (_directConversations)
        {
            if (_directConversations.TryGetValue(chat.PeerId, out var existing))
            {
                UI(() => { SelectConversation(existing); tcs.SetResult(); });
                return tcs.Task;
            }
            var title = chat.IsNotes ? chat.DisplayName : chat.DisplayName + " (direct)";
            conv = new ConversationVm(title, isRoom: false, chat.SendAsync, chat.Retry) { PeerId = chat.PeerId.Value, IsNotes = chat.IsNotes };
            conv.TimerLoad = _ => DisappearPrefs.Get(_settings, DisappearPrefs.DirectKey(chat.PeerId.Value));
            conv.TimerSave = (_, timer) => { if (DisappearPrefs.Set(_settings, DisappearPrefs.DirectKey(chat.PeerId.Value), timer)) SaveChannelPrefs(); };
            chat.DeliveryChanged += s => UI(() => conv.ApplyDelivery(s, chat.GetDeliveryDetails(s.MessageId)));
            // Another of your devices read it: nothing here is new any more.
            chat.ReadChanged += () => UI(() => conv.Unread = 0);
            chat.TypingChanged += () => UI(() => conv.SetTyping(chat.IsTyping ? new[] { chat.DisplayName } : Array.Empty<string>()));
            chat.TheyReadChanged += () => UI(() => conv.SetTheyRead(chat.TheyReadUpTo));
            conv.SetTheyRead(chat.TheyReadUpTo);
            _directConversations[chat.PeerId] = conv;
        }

        var kept = chat.History;
        chat.MessageReceived += m => UI(() => OnMessage(conv, ToVm(m), announce: !m.IsCatchUp));
        chat.ReactionsChanged += _ => UI(() => ScheduleReactions(conv));
        chat.ActivityChanged += key => UI(() => RefreshActivity(conv, key));
        chat.MessageEdited += key => UI(() =>
        {
            if (conv.FindByKey(key) is { } shown && chat.GetMessage(key) is { Edited: true } edited) shown.ApplyEdit(edited.Parts.Body);
        });
        WireReactions(conv, chat.GetReactions, (key, emoji, on, _) => chat.SendReactionAsync(key, emoji, on),
            (key, custom, on, _) => chat.SendReactionAsync(key, custom, on));
        conv.EarlierSource = async (_, _, beforeId) =>
        {
            var page = await Task.Run(() => chat.GetEarlierHistory(beforeId, 100));
            return (page.Messages.Select(ToVm).ToList(), page.HasMore);
        };
        conv.AskOthersForEarlier = (_, _, id) => chat.RequestEarlierHistory(id);
        chat.EarlierHistoryReceived += () => UI(() => { conv.NoteEarlierArrived(); RefreshReactions(conv); if (_selected == conv) MaybeLoadEarlier(); });
        // History taken in from the account's kept copy: what is missing from the window is added (a direct message is never removed by it).
        chat.HistoryChanged += () => UI(() =>
        {
            foreach (var m in chat.History) conv.Add(ToVm(m));
            // Notes deleted on another of your devices (or in the kept history) go from the screen.
            if (chat.IsNotes && chat.DeletedNotesAmong(conv.Messages.Where(m => m.Id != null).Select(m => m.Id!).ToList()) is { Count: > 0 } gone) conv.Drop(new HashSet<string>(gone));
            RefreshReactions(conv);
        });
        UI(() =>
        {
            foreach (var m in kept) conv.Add(ToVm(m));
            RefreshReactions(conv);
            if (chat.Peer != null && !chat.IsNotes) Remember(chat.Peer);
            _conversations.Add(conv);
            RefreshPins();
            RefreshPeers();
            if (_selected == null) SelectConversation(conv);
            tcs.SetResult();
        });
        return tcs.Task;
    }

    // A message from one of your devices can arrive before this device knows that the device is yours; it moves to your side once it does.
    private void ClaimOwnMessages()
    {
        if (_node == null) return;
        foreach (var conv in _conversations)
            foreach (var vm in conv.AllMessages)
                if (!vm.IsMine && vm.Source is { } m && _node.IsMyDevice(m.From.Id))
                    vm.ClaimAsMine();
    }

    private MessageVm ToVm(ChatMessage m)
    {
        Remember(m.From);
        bool mine = _node != null && _node.IsMyDevice(m.From.Id);
        // A call is a line in the chat ("Ana is calling", "Missed call from Ana"), not an invitation to a room.
        if (m.Ring != null)
        {
            bool missed = !DirectCalls.IsRinging(m.Timestamp, DateTimeOffset.UtcNow);
            return new MessageVm(m.Timestamp, "", DirectCalls.Line(mine, m.From.DisplayName, missed), m.IsCatchUp, isSystem: true, id: m.Id) { Source = m, Key = m.Key };
        }
        var parts = m.Parts;
        var invite = m.Invite;
        var friend = m.Friend;
        var vm = new MessageVm(m.Timestamp, m.From.DisplayName, invite != null || friend != null ? "" : m.File != null ? m.FileCaption : parts.Body, m.IsCatchUp, isMine: mine, id: m.Id, attachment: m.Attachment)
        {
            Poll = parts.Poll, Activity = parts.Activity, Invite = invite, Friend = friend, File = m.File, Source = m, IsEdited = m.Edited, Account = m.From.Account.Value, Key = m.Key, ReplyKey = parts.ReplyTo, Mentions = parts.Mentions, Card = parts.Preview, Emoji = parts.Emoji, DisappearAfter = parts.DisappearAfter,
            MentionsMe = _node != null && NamesMe(m),
            Channel = m.Channel,
        };
        if (m.Attachment != null) TrackAttachment(vm);
        if (m.File != null) TrackFile(vm);
        if (parts.Activity != null) SetUpActivity(vm, m);
        // What became of a message of yours, from this run or an earlier one.
        if (mine && _node?.GetDelivery(m.Id) is { } status)
        {
            vm.Recipients = _node.GetDeliveryDetails(m.Id);
            vm.DeliveryDetail = ConversationVm.DescribeRecipients(vm.Recipients);
            vm.Delivery = status;
        }
        vm.FriendOpen = friend is { Kind: FriendMessageKind.Ask } && !mine && Friends.StateOf(_settings, m.From.Account.Value) == FriendStates.AskedYou;
        return vm;
    }

    // Named by name, or by @everyone from someone who may call everyone.
    private bool NamesMe(ChatMessage m) =>
        _node != null && _roomConversations.Keys.FirstOrDefault(r => r.Name == m.Room) is { } room
            ? room.Names(m, _node.AccountId)
            : _node != null && m.Parts.Mentions.Any(x => x.Account == _node.AccountId);

    private readonly Dictionary<string, List<MessageVm>> _attachmentVms = new();

    private void TrackAttachment(MessageVm vm)
    {
        var hash = vm.Attachment!.Hash;
        if (!_attachmentVms.TryGetValue(hash, out var list)) _attachmentVms[hash] = list = new List<MessageVm>();
        list.Add(vm);
        _ = LoadAttachmentAsync(vm, force: false);
    }

    private async Task LoadAttachmentAsync(MessageVm vm, bool force)
    {
        if (_node == null || vm.Source == null || vm.Attachment is not { } a) return;
        if (!_node.HasAttachment(a.Hash))
        {
            var state = await _node.FetchAttachmentAsync(vm.Source, force);
            if (state != AttachmentState.Ready) { UI(() => vm.Apply(new AttachmentUpdate(a.Hash, state, 0, a.Size))); return; }
        }
        await ShowAttachmentAsync(vm, a.Hash);
    }

    private async Task ShowAttachmentAsync(MessageVm vm, string hash)
    {
        var node = _node;
        var bytes = await Task.Run(() => node?.ReadAttachment(hash));
        if (bytes != null) UI(() => vm.SetImage(bytes));
    }

    private void OnAttachmentChanged(AttachmentUpdate update)
    {
        // The picture of a custom emoji a message uses has arrived: the words are drawn again with it.
        if (update.State == AttachmentState.Ready)
        {
            foreach (var vm in _conversations.SelectMany(c => c.AllMessages).Where(m => m.Emoji != null && m.Emoji.Any(e => e.Hash == update.Hash)).ToList())
                vm.RaiseEmoji();
            // ...and the same for a custom emoji someone put on a message as a reaction.
            foreach (var vm in _conversations.SelectMany(c => c.AllMessages).Where(m => m.Reactions.Any(c => c.Custom?.Hash == update.Hash)).ToList())
                vm.RaiseReactionPictures(update.Hash);
        }
        if (!_attachmentVms.TryGetValue(update.Hash, out var list)) return;
        foreach (var vm in list.ToList())
        {
            if (update.State == AttachmentState.Ready) _ = ShowAttachmentAsync(vm, update.Hash);
            else vm.Apply(update);
        }
    }

    private void Download_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MessageVm vm }) return;
        vm.Apply(new AttachmentUpdate(vm.Attachment!.Hash, AttachmentState.Fetching, 0, vm.Attachment.Size));
        _ = LoadAttachmentAsync(vm, force: true);
    }

    private async void Attach_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is not { } chat) return;
        var target = (chat, DraftChannel(chat));
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a picture or GIF",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Pictures") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp" } } },
        });
        if (files.Count > 0) await HoldFileAsync(files[0], target);
    }

    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, int limit)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(buffer)) > 0)
        {
            if (ms.Length + n > limit) return null;
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    private async Task SendPictureAsync(byte[] original, string fileName)
    {
        if (_selected is { } conv && await SendPictureToAsync(conv, original, fileName, InputBox.Text?.Trim() ?? "", _replyTo))
        {
            InputBox.Text = "";
            ClearReply();
        }
    }

    // A picture, with words under it, to the chat (or the channel on show of the room) given. False when it could not be sent, which has been said.
    private async Task<bool> SendPictureToAsync(ConversationVm conv, byte[] original, string fileName, string caption, MessageVm? reply)
    {
        if (_node == null) return false;
        try
        {
            var prepared = await Task.Run(() => ImageTools.Prepare(original, fileName));
            var pictureRoom = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
            var pictureDirect = _directConversations.FirstOrDefault(kv => kv.Value == conv);
            var attachment = await _node.RelayAttachmentAsync(_node.PrepareAttachment(prepared.Bytes, prepared.FileName, prepared.Thumbnail),
                pictureRoom, pictureRoom == null && pictureDirect.Value == conv ? pictureDirect.Key : null);
            var timer = conv.DisappearFor(conv.IsRoom ? conv.CurrentChannel : null);
            var id = await conv.Send(attachment.ToText(caption, reply?.Key, timer));
            var vm = new MessageVm(DateTimeOffset.Now, _node.DisplayName, caption, isMine: true, id: id, attachment: attachment)
            {
                Channel = conv.IsRoom ? conv.CurrentChannel : null,
                Key = ChatMessage.KeyOf(_node.Id, id), ReplyKey = reply?.Key, DisappearAfter = timer,
            };
            vm.SetImage(prepared.Bytes);
            conv.Add(vm);
            if (conv == _selected) ScrollToEnd();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // A picture that could not be sent is worth a message that cannot be missed, not just a line in the status bar.
            StatusText.Text = ex.Message;
            await Dialogs.MessageAsync(this, "Yaparr", ex.Message);
            return false;
        }
    }

    // Messages that arrive while catching up on history are shown but never announced.
    private void OnMessage(ConversationVm conv, MessageVm message, bool announce)
    {
        // That someone took you off their friends changes the list and nothing else: it is not shown, not counted and not announced.
        if (message.Friend is { Kind: FriendMessageKind.Remove }) { ReceiveFriendMessage(conv, message); return; }
        // The end of a call (declined, or the caller gave up) only stops the ringing.
        if (message.Source?.CallEnd is { } callEnd) { ReceiveCallEnd(conv, message, callEnd); return; }
        conv.Add(message);
        RefreshPins();   // the conversation with the newest message goes first, below the pinned ones
        if (message.Channel != null && RoomFor(conv) is { } arrivedIn && ChannelPrefs.RecentFirst(_settings, arrivedIn.RoomId)) ApplyChannelLayout(conv, arrivedIn);
        // A message in another channel of the open room waits like one in another room.
        bool viewing = conv == _selected && (message.Channel == null || message.Channel == conv.CurrentChannel);
        if (viewing)
        {
            FollowNewMessage(message);
            MarkRead(conv);
            if (message.Channel is { } shownChannel && RoomFor(conv) is { } shownRoom) MarkChannelRead(shownRoom, shownChannel, message.Time.ToUnixTimeMilliseconds());
        }
        else if (!message.IsMine) conv.NoteUnread(message.Channel, message.Highlight);
        // What you wrote on another device needs no announcing.
        if (announce && !message.IsMine && message.Source?.Ring is { } ring) { ReceiveRing(conv, message, ring); return; }
        if (announce && !message.IsMine) NotifyMessage(conv, message);
        if (announce && !message.IsMine && message.Invite != null) RecordInvite(conv, message);
        ReceiveFriendMessage(conv, message);
    }

    // A direct conversation you are looking at is read on all of your devices.
    private void MarkRead(ConversationVm conv)
    {
        if (_node != null && conv.IsDirect && conv.PeerId is { } peer)
            _node.GetDirectChat(new PeerId(peer)).MarkRead();
    }

    private void ScrollToEnd()
    {
        if (_selected is { Messages.Count: > 0 } conv)
            Dispatcher.UIThread.Post(() => MessageList.ScrollIntoView(conv.Messages[^1]), DispatcherPriority.Background);
    }

    private async void Send_Click(object? sender, RoutedEventArgs e) => await SendAsync();

    private static readonly string[] PictureExtensions = { ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".webp", ".bmp" };

    private static bool IsPictureName(string? name) =>
        name != null && PictureExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

    private bool _pasting;

    // Ctrl+V attaches a picture when that is what was copied (a picture file, a screenshot, a GIF, an image from a web page), to be sent
    // with Send, and pastes text otherwise. Some programs put a link or a caption next to the picture; that still counts as a picture, but a copied cell or a
    // paragraph of text is text.
    private async Task PasteAsync(bool inMessageBox)
    {
        if (_pasting || Clipboard is not { } clipboard || _selected == null) return;
        _pasting = true;
        _pasteTarget = (_selected, DraftChannel(_selected));
        try
        {
            var text = await clipboard.TryGetTextAsync();
            bool plainText = !string.IsNullOrWhiteSpace(text) && !LooksLikeLink(text);
            if (!plainText && await PastePictureAsync(clipboard)) return;
            if (inMessageBox && !string.IsNullOrEmpty(text)) InputBox.Paste();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Most often another program is holding the clipboard for a moment.
            StatusText.Text = "Couldn't paste: " + ex.Message;
            if (inMessageBox) { try { InputBox.Paste(); } catch (Exception) { } }
        }
        finally { _pasting = false; }
    }

    private static bool LooksLikeLink(string? text)
    {
        var line = text?.Trim();
        if (string.IsNullOrEmpty(line) || line.Contains('\n') || line.Contains('\t') || line.Length > 2000) return false;
        return line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
               || line.StartsWith("file://", StringComparison.OrdinalIgnoreCase) || IsPictureName(line);
    }

    // True if there was a picture to attach, or a reason to tell the user why not.
    private async Task<bool> PastePictureAsync(IClipboard clipboard)
    {
        var files = (await clipboard.TryGetFilesAsync())?.OfType<IStorageFile>().ToList();
        if (files is { Count: > 0 })
        {
            if (files.FirstOrDefault(f => IsPictureName(f.Name)) is { } file) { if (_pasteTarget is { } at) await HoldFileAsync(file, at); return true; }
            await Dialogs.MessageAsync(this, "Yaparr", "Only pictures can be sent in a message: PNG, JPEG, GIF, WebP or BMP.");
            return true;
        }

        using var data = await clipboard.TryGetDataAsync();
        if (data != null)
        {
            // Some programs put the GIF itself on the clipboard next to a still picture of it.
            if (await ReadRawAsync(data, "GIF", "image/gif") is { } gif) { HoldPicture(gif, "pasted.gif"); return true; }

            // A browser's Copy image of a GIF leaves only the first frame as a bitmap, plus the page's HTML, which names the GIF.
            if (await ReadRawAsync(data, "HTML Format", "text/html") is { } html
                && ClipboardPictures.FirstImageSource(System.Text.Encoding.UTF8.GetString(html)) is { } src)
            {
                if (ClipboardPictures.IsGifDataUrl(src) && ClipboardPictures.FromDataUrl(src, Attachment.MaxBytes) is { } inline)
                {
                    HoldPicture(inline, "pasted.gif");
                    return true;
                }
                if (ClipboardPictures.IsGifAddress(src, out var address))
                {
                    StatusText.Text = "Getting the GIF from " + address.Host + "…";
                    var fetched = await ClipboardPictures.DownloadAsync(address, Attachment.MaxBytes, _cts.Token);
                    if (fetched != null) { StatusText.Text = ""; HoldPicture(fetched, Path.GetFileName(address.AbsolutePath) is { Length: > 0 } name ? name : "pasted.gif"); return true; }
                    StatusText.Text = "Couldn't get the GIF from " + address.Host + ", so the still picture is attached instead.";
                }
            }
        }

        if (await clipboard.TryGetBitmapAsync() is { } bitmap)
        {
            using (bitmap)
            {
                using var ms = new MemoryStream();
                bitmap.Save(ms, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                HoldPicture(ms.ToArray(), "pasted.png");
            }
            return true;
        }
        return false;
    }

    private static async Task<byte[]?> ReadRawAsync(Avalonia.Input.IAsyncDataTransfer data, params string[] formats)
    {
        foreach (var item in data.Items)
            foreach (var format in formats)
            {
                object? raw;
                try { raw = await item.TryGetRawAsync(Avalonia.Input.DataFormat.CreateBytesPlatformFormat(format)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { continue; }
                switch (raw)
                {
                    case byte[] bytes: return bytes;
                    case ReadOnlyMemory<byte> memory: return memory.ToArray();
                    case Stream stream: await using (stream) return await ReadLimitedAsync(stream, 40 * 1024 * 1024);
                }
            }
        return null;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = _selected != null && InputBox.IsEnabled && e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Any(f => IsPictureName(f.Name)) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_selected is { } chat && InputBox.IsEnabled && e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault(f => IsPictureName(f.Name)) is { } file)
            await HoldFileAsync(file, (chat, DraftChannel(chat)));
    }

    // Ctrl+V (Command+V on a Mac, Shift+Insert) pastes a picture from anywhere in the window except another text box.
    private void OnPasteKey(object? sender, KeyEventArgs e)
    {
        bool paste = (e.Key == Key.V && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta) || (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.Shift);
        if (!paste || !InputBox.IsEnabled) return;
        if (FocusManager?.GetFocusedElement() is TextBox focused && focused != InputBox) return;
        // Handled here, since the text box would otherwise paste its own copy of the text next to the picture.
        bool inMessageBox = FocusManager?.GetFocusedElement() == InputBox;
        e.Handled = true;
        _ = PasteAsync(inMessageBox);
    }

    private async void InputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (HandleComposerKey(e)) { e.Handled = true; return; }
        // Up in an empty box changes your last message, as in most chat apps.
        if (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.None && string.IsNullOrEmpty(InputBox.Text) && _editing == null && EditLastMessage()) { e.Handled = true; return; }
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; await SendAsync(); }
    }

    private async Task SendAsync()
    {
        var conv = _selected;
        var text = InputBox.Text?.Trim() ?? "";
        if (conv == null || _node == null) return;
        if (_editing == null && await SendWaitingAsync()) return;
        if (text.Length == 0) return;

        if (_editing is { Key: { } editKey } editing)
        {
            var editRoom = SelectedRoom;
            var editDirect = editRoom == null ? DirectChatFor(conv) : null;
            if (editRoom == null && editDirect == null) return;
            try
            {
                // Unchanged words are not worth an edit.
                if (text != editing.Text) { if (editRoom != null) await editRoom.EditMessage(editKey, text, editing.Channel); else await editDirect!.EditMessage(editKey, text); }
                ClearReply();   // gives back what was in the box before the edit
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException) { StatusText.Text = ex.Message; }
            return;
        }

        try
        {
            var reply = _replyTo;
            var mentions = conv.IsRoom ? ActiveMentions(text) : new List<Mention>();
            var preview = await PreviewForAsync(text);
            // The custom emoji the words use go with the message, so everyone sees them whether they are yours or the room's.
            var emoji = CustomEmojiFor(text, conv.IsRoom ? SelectedRoom : null);
            var timer = conv.DisappearFor(conv.IsRoom ? conv.CurrentChannel : null);
            var id = await conv.Send(MessageEnvelope.Wrap(text, reply?.Key, mentions, preview, emoji, disappearAfter: timer));
            InputBox.Text = "";
            ClearReply();
            _chosenMentions.Clear();
            conv.Add(new MessageVm(DateTimeOffset.Now, _node.DisplayName, text, isMine: true, id: id)
            {
                Channel = conv.IsRoom ? conv.CurrentChannel : null,
                Key = ChatMessage.KeyOf(_node.Id, id), ReplyKey = reply?.Key, Mentions = mentions, Card = preview, Emoji = emoji.Count == 0 ? null : emoji, DisappearAfter = timer,
            });
            ScrollToEnd();
        }
        catch (InvalidOperationException ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    // The ship sails along the message box only while there is a chat to write in, nothing is typed, and the box is not being used.
    private void ShowInputShip()
    {
        InputShip.IsVisible = InputBox.IsEnabled && string.IsNullOrEmpty(InputBox.Text) && !InputBox.IsFocused && FitzgeraldShip.IsHerDay(DateTime.Now);
        MemorialText.IsVisible = InputBox.IsEnabled && FitzgeraldShip.IsHerDay(DateTime.Now);
        UpdateComposer();
    }

    private void ConversationList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_selecting) return;
        var list = (ListBox)sender!;
        var other = list == RoomList ? ChatList : RoomList;
        var picked = list.SelectedItem as ConversationVm;
        if (picked == null && other.SelectedItem != null) return;   // the other list has taken over
        if (picked != null)
        {
            _selecting = true;
            try { other.SelectedItem = null; }
            finally { _selecting = false; }
        }
        _selected = picked;
        RememberConversation(picked);
        if (picked is { IsRoom: true }) OpenOnly(picked);
        MarkNotificationsRead(picked);
        SyncDraft();   // before the composer is reset: what was typed goes with the chat it was typed in
        ResetComposerExtras();
        ResetJump();
        UpdateInlineScreen();
        UpdateSharerPanel();
        bool has = _selected != null;
        UpdateCanWrite();
        MessageList.ItemsSource = _selected?.Messages;
        HeaderText.Text = _selected?.Name ?? "Welcome to Yaparr";
        HeaderSubtitle.Text = _selected?.Subtitle ?? "Serverless chat between friends";
        EmptyPanel.IsVisible = !has;
        UpdateChatEmptyHint();
        ShipPanel.IsVisible = !has && FitzgeraldShip.IsHerDay(DateTime.Now);
        DetailsPanel.DataContext = _selected;
        VoicePanel.DataContext = _selected;
        VoiceBar.DataContext = _selected;
        TypingLine.DataContext = _selected;
        CallButton.DataContext = _selected;
        RoomToggle.IsEnabled = has;
        if (!has) RoomToggle.IsChecked = false;
        RefreshMembers();
        RefreshPeers();
        ShowNotUpdated();
        UpdateHeaderSubtitle();
        if (_selected != null)
        {
            if (!_restoringRooms)
            {
                _selected.Opened();
                MarkShownRead(_selected);
            }
            UpdateComposer();
            MarkRead(_selected);
            ScrollToEnd();
            ShowNewLine(_selected);
            InputBox.Focus();
        }
    }

    private void RefreshMembers()
    {
        if (_selected is not { IsRoom: true } conv) return;
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room == null) return;
        int others = room.Members.Where(m => _node?.IsMyDevice(m.Id) != true).Select(m => m.Account).Distinct().Count();
        conv.MembersText = (others == 0 ? "Only you right now" : $"You and {others} other{(others == 1 ? "" : "s")} online")
            + (room.MyRole switch { RoomRole.Owner => "  ·  you own this room", RoomRole.Admin => "  ·  you are an admin", _ => "" });
        UpdateHeaderSubtitle();
    }

    private async void CopyPeerId_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected?.PeerId is not { } id) return;
        StatusText.Text = await Dialogs.CopyAsync(this, id)
            ? "Their peer ID was copied to the clipboard."
            : "Couldn't copy: another program is using the clipboard. Try again.";
    }

    // A chat or channel with no messages yet says what it is for, instead of a blank page.
    private void UpdateChatEmptyHint()
    {
        var text = _selected is not { } chat || MessageList.ItemCount > 0 ? null
            : chat.IsRoom ? (chat.ShowChannels ? $"No messages in #{chat.CurrentChannelName} yet." : "No messages here yet.")
            : chat.IsNotes ? "Notes to self are only for you, and are kept on all your devices. Use them for links, reminders, or anything to move between computers."
            : $"No messages with {chat.Name} yet. Say hello.";
        ChatEmptyHint.Text = text;
        ChatEmptyHint.IsVisible = text != null;
    }

    private async void CopyInvite_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected?.Invite is not { } invite) return;
        StatusText.Text = await Dialogs.CopyAsync(this, invite)
            ? "Invite copied. Anyone who has it can join this room, so share it carefully."
            : "Couldn't copy: another program is using the clipboard. Try again.";
    }
}
