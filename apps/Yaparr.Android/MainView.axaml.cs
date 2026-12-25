using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

/// <summary>
/// The whole app: first start (a name, or linking to a computer), the list of rooms and direct chats, and a chat. The connection itself
/// (<see cref="Session"/>) belongs to the process (<see cref="AppHost"/>), not to this screen, so it can go on with the screen closed.
/// </summary>
public partial class MainView : UserControl
{
    private AppData _data => AppHost.Data;
    private AppSettings _settings => AppHost.Settings;
    private readonly Dictionary<Chat, System.Collections.Specialized.NotifyCollectionChangedEventHandler> _watched = new();
    private readonly List<Action> _unhooks = new();
    private readonly Control[] _screens;
    private Session? _session;
    private Chat? _current;
    private Func<Task>? _confirmed;
    private bool _linksReady, _handlingLinks;

    public MainView()
    {
        InitializeComponent();
        AddHandler(Yaparr.Plugins.Avalonia.ActivityBoard.CellTappedEvent, ActivityCellTapped);
        Yaparr.Plugins.Avalonia.ActivityPictures.Fetcher = (hash, size, force) => _session?.FetchActivityPictureAsync(_current, hash, size, force) ?? Task.FromResult(Yaparr.Chat.AttachmentState.Unavailable);
        Messages.TemplateApplied += MessagesTemplateApplied;
        // The box takes several lines (a pasted report, say); Enter still sends, so it is caught before the box turns it into a new line.
        InputBox.AddHandler(KeyDownEvent, InputKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _screens = new Control[] { WelcomePanel, NamePanel, ExistingPanel, LinkPanel, ServerRestorePanel, ListPanel, FriendsPanel, VoiceTabPanel, ChatPanel, SettingsPanel, NotificationsPanel, SearchPanel, LockPanel };
        AttachedToVisualTree += (_, _) => OnAttached();
        AppUpdater.InstallFailed += OnUpdateInstallFailed;
        LinkInbox.Arrived += OnLinkArrived;
        NfcShareService.Shared += OnTapShared;
        MainActivity.TapShareEnded += EndTapShare;
        ChatInbox.Arrived += OpenFromNotification;
        DetachedFromVisualTree += (_, _) => Unhook();
        // Messages are not picked from the list: a press does something (a long press opens the actions), and nothing stays highlighted.
        Messages.SelectionChanged += (_, _) => Messages.SelectedItem = null;
        // A touch of the chat list starts without a long press behind it (see ChatHeld).
        ChatList.AddHandler(PointerPressedEvent, (_, _) => _chatHeld = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        if (AppHost.Locked) ShowLockScreen();
        else LoadProfile();
    }

    // Everything that reads the profile: at once, or after the app lock's passphrase.
    private void LoadProfile()
    {
        NameBox.Text = _settings.DisplayName ?? "";
        ApplyTheme();
        // A phone that has an account but no name (it was made, then closed before the name was typed) only needs the name; there is nothing to go back to.
        if (_data.HasIdentity) { NameBackButton.IsVisible = false; ShowOnly(NamePanel); }
        else ShowOnly(WelcomePanel);
        ShowSecurityNotice();
        _ = CheckForUpdateAtStartAsync();
        // A phone that has been used before opens straight onto its rooms.
        if (_data.HasIdentity && !string.IsNullOrWhiteSpace(_settings.DisplayName)) _ = BeginAsync(_settings.DisplayName);
        if (AppHost.TakeRepairNotice() is { } repaired) Ask(repaired, "OK", () => Task.CompletedTask);
    }

    private void OnLinkArrived() => _ = HandleLinksAsync();

    // The screen is gone: what it listened to on the process's session and inboxes no longer reaches it.
    private void Unhook()
    {
        LinkInbox.Arrived -= OnLinkArrived;
        NfcShareService.Shared -= OnTapShared;
        MainActivity.TapShareEnded -= EndTapShare;
        ChatInbox.Arrived -= OpenFromNotification;
        AppUpdater.InstallFailed -= OnUpdateInstallFailed;
        _keyboardUndo?.Invoke();
        foreach (var undo in _unhooks) undo();
        _unhooks.Clear();
        foreach (var (chat, handler) in _watched) chat.Shown.CollectionChanged -= handler;
        _watched.Clear();
    }

    // A notification was tapped: its chat opens, over whatever was open. Waits for the session to be ready.
    private void OpenFromNotification()
    {
        if (_session is not { Started: true } session || ChatInbox.Take() is not { } key) return;
        if (session.FindChat(key) is not { } chat) return;
        for (int i = 0; AnyOverlay && i < 20 && GoBack(); i++) { }
        if (ChatPanel.IsVisible) BackToList();
        OpenChat(chat);
    }

    private void OnAttached()
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        // The on-screen keyboard covers the bottom of the app, so the message box is lifted above it.
        if (top.InputPane is { } pane)
        {
            // Making the page shorter does not scroll it, so the box being typed in can be left out of sight below the keyboard: it is brought into view
            // when the keyboard opens, and when another box is picked while it is open. After a moment, once the shorter page has been laid out.
            void ShowTyped() => DispatcherTimer.RunOnce(() => (top.FocusManager?.GetFocusedElement() as TextBox)?.BringIntoView(), TimeSpan.FromMilliseconds(150));
            pane.StateChanged += (_, e) =>
            {
                Root.Margin = new Avalonia.Thickness(0, 0, 0, e.NewState == InputPaneState.Open ? e.EndRect.Height : 0);
                if (e.NewState == InputPaneState.Open) ShowTyped();
            };
            AddHandler(InputElement.GotFocusEvent, (_, e) => { if (e.Source is TextBox && pane.State == InputPaneState.Open) ShowTyped(); });
            // Switching to another app with the keyboard open can close it without this ever being told, which left the space it took empty.
            // So when the app comes back, and when going back to the list, what Android says about the keyboard decides.
            void Sync()
            {
                if (MainActivity.Instance?.KeyboardShown == false || pane.State != InputPaneState.Open) Root.Margin = new Avalonia.Thickness(0);
            }
            Action resumed = () => { Sync(); DispatcherTimer.RunOnce(Sync, TimeSpan.FromMilliseconds(400)); };
            MainActivity.Resumed += resumed;
            _keyboardUndo = () => MainActivity.Resumed -= resumed;
            _syncKeyboard = Sync;
        }
        // The phone's back button goes one step back inside the app instead of leaving it.
        top.BackRequested += (_, e) => e.Handled = GoBack();
    }

    private void ShowOnly(Control screen)
    {
        EndTapShare();
        if (screen == ListPanel) ShowMyFace();
        foreach (var s in _screens) s.IsVisible = s == screen;
        UpdateTabs(screen);
    }

    private bool AnyOverlay => AddPanel.IsVisible || PeoplePanel.IsVisible || ConfirmPanel.IsVisible || RoutePanel.IsVisible || PicturePanel.IsVisible || ActivityPanel.IsVisible || ActionPanel.IsVisible || PromptPanel.IsVisible || BlockedPanel.IsVisible || NetworkPanel.IsVisible || SoundPanel.IsVisible || ShelfPanel.IsVisible || SharePanel.IsVisible || WatchPanel.IsVisible || ReactPanel.IsVisible || CodePanel.IsVisible || CloudAccountPanel.IsVisible || PollPanel.IsVisible || ChannelPanel.IsVisible || VoicePanel.IsVisible;

    // One step back; false when there is nothing to go back to and the phone may leave the app.
    private bool GoBack()
    {
        if (CodePanel.IsVisible) { if (!_codeMustBeCopied) CodeCancelClicked(null, new RoutedEventArgs()); return true; }
        if (PromptPanel.IsVisible) { PromptCancelClicked(null, new RoutedEventArgs()); return true; }
        if (BlockedPanel.IsVisible) { BlockedPanel.IsVisible = false; return true; }
        if (ChannelPanel.IsVisible) { ChannelPanel.IsVisible = false; return true; }
        if (PollPanel.IsVisible) { PollPanel.IsVisible = false; return true; }
        if (ActionPanel.IsVisible) { ActionPanel.IsVisible = false; return true; }
        if (VoicePanel.IsVisible) { VoicePanel.IsVisible = false; return true; }
        if (ShelfPanel.IsVisible) { ShelfPanel.IsVisible = false; return true; }
        if (WatchPanel.IsVisible) { CloseWatch(); return true; }
        if (SharePanel.IsVisible) { SharePanel.IsVisible = false; return true; }
        if (ReactPanel.IsVisible) { ReactPanel.IsVisible = false; return true; }
        if (SoundPanel.IsVisible) { SoundPanel.IsVisible = false; return true; }
        if (NetworkPanel.IsVisible) { NetworkPanel.IsVisible = false; return true; }
        if (CloudAccountPanel.IsVisible) { CloudAccountPanel.IsVisible = false; return true; }
        if (ActivityPanel.IsVisible) { ActivityCloseClicked(null, new RoutedEventArgs()); return true; }
        if (PicturePanel.IsVisible) { PictureCloseClicked(null, new RoutedEventArgs()); return true; }
        if (RoutePanel.IsVisible) { RoutePanel.IsVisible = false; return true; }
        if (ConfirmPanel.IsVisible) { ConfirmNoClicked(null, new RoutedEventArgs()); return true; }
        if (PeoplePanel.IsVisible) { PeoplePanel.IsVisible = false; return true; }
        if (AddPanel.IsVisible) { AddPanel.IsVisible = false; return true; }
        if (SettingsPanel.IsVisible) { SettingsBackClicked(null, new RoutedEventArgs()); return true; }
        if (NotificationsPanel.IsVisible) { NotificationsBackClicked(null, new RoutedEventArgs()); return true; }
        if (SearchPanel.IsVisible) { SearchBackClicked(null, new RoutedEventArgs()); return true; }
        if (FriendsPanel.IsVisible || VoiceTabPanel.IsVisible) { ShowOnly(ListPanel); return true; }
        if (ChatPanel.IsVisible) { BackToList(); return true; }
        if (LinkPanel.IsVisible) { LinkBackClicked(null, new RoutedEventArgs()); return true; }
        if (ServerRestorePanel.IsVisible) { ServerRestoreBackClicked(null, new RoutedEventArgs()); return true; }
        if (ExistingPanel.IsVisible || (NamePanel.IsVisible && NameBackButton.IsVisible)) { WelcomeBackClicked(null, new RoutedEventArgs()); return true; }
        return false;
    }

    // ---- first start ----
    // A short wizard: "have you used Yaparr before?" -> a new person gives a name; someone who has brings their account from a computer or a backup.

    private void NewHereClicked(object? sender, RoutedEventArgs e)
    {
        StartStatus.Text = "";
        ShowOnly(NamePanel);
        NameBox.Focus();
    }

    private void HaveAccountClicked(object? sender, RoutedEventArgs e)
    {
        ExistingStatus.Text = "";
        ShowOnly(ExistingPanel);
    }

    private void WelcomeBackClicked(object? sender, RoutedEventArgs e) => ShowOnly(WelcomePanel);

    private async void StartClicked(object? sender, RoutedEventArgs e)
    {
        var name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0) { StartStatus.Text = "Type your name first."; return; }
        _settings.DisplayName = name;
        _data.SaveSettings(_settings);
        await BeginAsync(name);
    }

    private async Task BeginAsync(string name)
    {
        ShowOnly(ListPanel);
        // The session may already be there (the screen was closed and opened again while it stayed connected).
        var session = _session = AppHost.GetOrCreateSession();
        CameraTileView.Opener = (camera, surface, size) => _current is { } shown ? session.WatchCamera(shown, camera, surface, size) : null;
        HookSession(session);
        session.GatewayChanged -= ShowGateway;
        session.GatewayChanged += ShowGateway;
        session.RelayingChanged -= ShowRelaying;
        session.RelayingChanged += ShowRelaying;
        ShowGateway();
        ChatList.ItemsSource = session.Chats;
        ListStatus.Text = session.Started && session.ConnectionText.Length > 0 ? session.ConnectionText : "Connecting...";
        bool started = false;
        try
        {
            await AppHost.StartAsync(name);
            started = true;
            ShowMyFace();       // your picture is only known once the session has started
            EmptyHint.IsVisible = session.Chats.Count == 0;
            _linksReady = true;
            OpenFromNotification();
            await HandleLinksAsync();
            await Task.Delay(5000);
            await OfferNotificationsAsync();      // a phone restored from Yaparr Cloud is signed in at its first start: asked then, once
            await FirstBackupAtLaunchAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Android.Util.Log.Error("Yaparr", "could not start: " + ex);
            ListStatus.Text = "Could not start: " + ex.Message;
            // A start that never got going is explained in full; a later failure only needs its line.
            if (!started) Ask(StartupFailure.Describe(ex, _data.Directory), "OK", () => Task.CompletedTask);
        }
    }

    // What this screen shows of the session; undone when the screen goes (the session does not).
    private void HookSession(Session session)
    {
        foreach (var undo in _unhooks) undo();
        _unhooks.Clear();
        void On<T>(Action<T> add, Action<T> remove, T handler) { add(handler); _unhooks.Add(() => remove(handler)); }
        On<System.Collections.Specialized.NotifyCollectionChangedEventHandler>(h => session.Chats.CollectionChanged += h, h => session.Chats.CollectionChanged -= h,
            (_, _) => EmptyHint.IsVisible = session.Started && session.Chats.Count == 0);
        On<Action<string>>(h => session.Notice += h, h => session.Notice -= h, text => ListStatus.Text = text);
        HookCalls(session);
        On<Action>(h => session.ReportOffered += h, h => session.ReportOffered -= h, ShowReportBar);
        On<Action>(h => session.Notifications.Changed += h, h => session.Notifications.Changed -= h, () => Dispatcher.UIThread.Post(RefreshNotificationList));
        RefreshNotificationList();
        On<Action<PeerId>>(h => session.AvatarChanged += h, h => session.AvatarChanged -= h, _ => ShowMyPicture());
        On<Action<Chat>>(h => session.ChatRemoved += h, h => session.ChatRemoved -= h, c => { if (_current == c) BackToList(); });
        On<Action>(h => session.ProfilesChanged += h, h => session.ProfilesChanged -= h, OnProfilesChanged);
        On<Action<Chat>>(h => session.SoundsChanged += h, h => session.SoundsChanged -= h, c => { if (SoundPanel.IsVisible && c == _current) ShowSounds(); });
        On<Action<Chat, Line>>(h => session.EarlierLoaded += h, h => session.EarlierLoaded -= h, KeepPlaceAfterEarlier);
        On<Action<Chat>>(h => session.GifsChanged += h, h => session.GifsChanged -= h, async c => { if (ShelfPanel.IsVisible && _shelfShowsRoom && c == _current) await FillShelfAsync(); });
        On<Action<string>>(h => session.ConnectionChanged += h, h => session.ConnectionChanged -= h, text => ListStatus.Text = text);
        On<Action<string?, double?>>(h => session.SyncChanged += h, h => session.SyncChanged -= h, (text, progress) =>
        {
            SyncBanner.IsVisible = text != null;
            SyncText.Text = text ?? "";
            SyncBar.IsIndeterminate = progress == null;
            SyncBar.Value = progress ?? 0;
        });
        On<Action>(h => session.WatchEnded += h, h => session.WatchEnded -= h, () => Dispatcher.UIThread.Post(() => { if (WatchPanel.IsVisible) CloseWatch(); }));
    }

    // ---- linking to a computer ----

    private void LinkStartClicked(object? sender, RoutedEventArgs e)
    {
        ShowOnly(LinkPanel);
        LinkStatus.Text = "";
    }

    private void LinkBackClicked(object? sender, RoutedEventArgs e) => ShowOnly(ExistingPanel);

    private async void ScanClicked(object? sender, RoutedEventArgs e)
    {
        if (App.Scanner == null) { LinkStatus.Text = "Scanning is not available here. Paste the code and passphrase instead."; return; }
        LinkStatus.Text = "";
        string? text;
        try { text = await App.Scanner.ScanAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LinkStatus.Text = "Could not scan: " + ex.Message;
            return;
        }
        if (text == null) return;
        if (LinkPairing.IsCode(text)) { CodeBox.Text = text.Trim(); await LinkWithCodeAsync(text); return; }
        if (!LinkQr.TryParse(text, out var code, out var passphrase))
        {
            LinkStatus.Text = "That is not a Yaparr link code.";
            return;
        }
        CodeBox.Text = code;
        PassphraseBox.Text = passphrase;
        await LinkAsync(code, passphrase);
    }

    private async void LinkClicked(object? sender, RoutedEventArgs e)
    {
        var typed = (CodeBox.Text ?? "").Trim();
        // A one-time code (twenty letters and digits); an older code is long and needs its passphrase too.
        if (string.IsNullOrWhiteSpace(PassphraseBox.Text) && LinkPairing.TryParseCode(typed, out _)) { await LinkWithCodeAsync(typed); return; }
        await LinkAsync(typed, (PassphraseBox.Text ?? "").Trim());
    }

    // The settings of the throwaway node that meets the device that made a code: this phone's network settings, nothing else.
    private ChatNodeOptions MeetingOptions(PeerIdentity meeting)
    {
        var traversal = TraversalOptions.Load(Path.Combine(_data.Directory, "network.json"));
        return new ChatNodeOptions
        {
            Identity = meeting,
            DisplayName = "linking",
            Traversal = traversal,
            EnableLocalDiscovery = traversal.LocalDiscovery,
            Dht = new Yaparr.Discovery.Dht.DhtOptions { NodeCachePath = Path.Combine(_data.Directory, "dht-nodes.txt") },
            MeasureUpload = false,
            FindOwnDevices = false,
        };
    }

    // A one-time code: this phone finds the device that made it, which gives it an identity of the account. It has to be on and connected.
    private async Task LinkWithCodeAsync(string code)
    {
        LinkButton.IsEnabled = ScanButton.IsEnabled = false;
        LinkStatus.Text = "Looking for your computer. It needs to be on and connected...";
        try
        {
            var linked = await LinkClient.LinkAsync(code, MeetingOptions, TimeSpan.FromMinutes(2));
            _data.SaveIdentity(linked.Identity);
            linked.Identity.Dispose();
            _settings.DisplayName = linked.DisplayName;
            _data.SaveSettings(_settings);
            AppHost.LinkedEntries = linked.Entries;
            NameBox.Text = linked.DisplayName;
            CodeBox.Text = PassphraseBox.Text = "";
            await BeginAsync(linked.DisplayName);
            _session?.BeginDeviceSearch();
            ListStatus.Text = $"Linked: you are {linked.DisplayName} here too.";
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or TimeoutException)
        {
            LinkStatus.Text = ex.Message;
        }
        finally { LinkButton.IsEnabled = ScanButton.IsEnabled = true; }
    }

    private async Task LinkAsync(string code, string passphrase)
    {
        if (code.Length == 0 || passphrase.Length == 0) { LinkStatus.Text = "Enter the code and the passphrase."; return; }
        LinkButton.IsEnabled = ScanButton.IsEnabled = false;
        LinkStatus.Text = "Linking...";
        try
        {
            var linked = await Task.Run(() => DeviceLink.Open(code, passphrase));
            _data.SaveIdentity(linked.Identity);
            linked.Identity.Dispose();
            _settings.DisplayName = linked.DisplayName;
            _data.SaveSettings(_settings);
            AppHost.LinkedEntries = linked.Entries;
            NameBox.Text = linked.DisplayName;
            CodeBox.Text = PassphraseBox.Text = "";
            // The rooms of the account come from the computer once this phone has connected to it.
            await BeginAsync(linked.DisplayName);
            _session?.BeginDeviceSearch();
            ListStatus.Text = $"Linked: you are {linked.DisplayName} here too.";
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidOperationException)
        {
            LinkStatus.Text = ex.Message;
        }
        finally { LinkButton.IsEnabled = ScanButton.IsEnabled = true; }
    }

    // ---- links ----

    // The links that were opened in the app, one at a time: the next waits until the question the last one asked is answered. A link
    // only asks, and the person decides.
    private async Task HandleLinksAsync()
    {
        if (!_linksReady || _handlingLinks || _session is not { Started: true } session) return;
        _handlingLinks = true;
        try
        {
            while (!AnyOverlay && LinkInbox.Take() is { } link)
            {
                if (link.Kind == DeepLinkKind.Join) HandleJoinLink(session, link.Value);
                else if (link.Kind == DeepLinkKind.BackupSignIn) HandleBackupSignInLink(link);
                else HandleChatLink(session, link.Value);
            }
        }
        finally { _handlingLinks = false; }
        await Task.CompletedTask;
    }

    private void HandleJoinLink(Session session, string invite)
    {
        RoomKey key;
        try { key = RoomKey.Parse(invite); }
        catch (FormatException) { return; }
        // Already in the room: just show it.
        if (session.FindRoom(key) is { } have) { OpenChat(have); return; }
        // Not yet: the room is named and confirmed on the sheet that joins rooms.
        if (_current != null) BackToList();
        ShowAdd(AddMode.Join);
        RoomNameBox.Text = "";
        RoomInviteBox.Text = invite;
        AddStatus.Text = "A link is asking you to join a room. Once you join, the other members can see your IP address, and anyone with the link can join too. " +
                         "Only join if you trust whoever sent it. Name the room (only you see the name), then tap Join the room.";
        RoomNameBox.Focus();
    }

    private void HandleChatLink(Session session, string id)
    {
        if (id == session.AccountId) { ListStatus.Text = "That link is for your own ID."; return; }
        var person = new PeerId(id);
        // A link to a person (or a tap of their phone) is a friend request: friends and those you have asked just open the chat.
        var state = session.FriendState(id);
        if (state is FriendStates.Friends or FriendStates.Asked && session.FindDirect(person) is { } known)
        {
            OpenChat(known);
            if (state == FriendStates.Asked) ShowChatNote(known, "You have asked them already; they have not answered yet");
            return;
        }
        if (_current != null) BackToList();
        var name = session.FindDirect(person)?.Title ?? person.Short;
        var question = state == FriendStates.AskedYou
            ? $"{name} has asked to be your friend, and this link is for them. Accept and you are friends. They will be able to see your IP address."
            : $"A link is asking you to send {name} a friend request. They will be able to see your IP address, and you are friends once they accept. Only continue if you trust whoever sent it.";
        Ask(question, state == FriendStates.AskedYou ? "Accept" : "Send request", async () =>
        {
            try
            {
                ListStatus.Text = "Looking for them. This can take a minute if they just came online...";
                var chat = await session.OpenDirectAsync(person);
                ListStatus.Text = state is FriendStates.Friends or FriendStates.Asked ? "" : await session.AskToBeFriendsAsync(chat);
                OpenChat(chat);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or TimeoutException)
            {
                ListStatus.Text = "Could not reach them: " + ex.Message;
            }
        });
    }

    // ---- the list ----

    private void ChatSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (ChatList.SelectedItem is not Chat chat) return;
        ChatList.SelectedItem = null;
        // The finger that held a row (see ChatHeld) is lifted: that is not a tap to open it.
        if (_chatHeld) { _chatHeld = false; return; }
        OpenChat(chat);
    }

    // Set while a long press on a row is going on; every new touch of the list starts without it.
    private bool _chatHeld;

    // A long press on a room or chat in the list: pin it or unpin it, and move a pinned one up or down among the pinned ones.
    private void ChatHeld(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || sender is not Control { DataContext: Chat chat } || _session is not { } session) return;
        e.Handled = true;
        _chatHeld = true;
        ActionTitle.Text = chat.Title;
        ActionList.Children.Clear();
        AddAction(chat.IsPinned ? "Unpin" : "Pin", () => session.TogglePin(chat));
        if (session.CanMovePin(chat, -1)) AddAction("Move up", () => session.MovePin(chat, -1));
        if (session.CanMovePin(chat, 1)) AddAction("Move down", () => session.MovePin(chat, 1));
        if (chat.UnreadChannels.Count > 0) AddAction("Mark as read", () => session.MarkAllRead(chat));
        if (session.Chats.Any(c => c != chat && c.UnreadChannels.Count > 0)) AddAction("Mark everything as read", () => session.MarkEverythingRead());
        ActionPanel.IsVisible = true;
    }

    // ---- the soundboard ----

    private void SoundboardClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || _current == null) return;
        SilenceCheck.IsChecked = _session.SoundsSilenced;
        ShowSounds();
        SoundPanel.IsVisible = true;
    }

    private void ShowSounds()
    {
        if (_session == null || _current is not { } chat) return;
        SoundList.Children.Clear();
        var sounds = _session.SoundsOf(chat);
        if (sounds.Count == 0)
            SoundList.Children.Add(new TextBlock { Text = "No sounds yet. Add one from an audio file (WAV, MP3 or OGG): a sound is up to 20 seconds, and for a longer file you choose where it starts.", TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
        SoundList.Children.Add(new TextBlock { Text = "To silence the sounds one person plays, tap their name in the voice bar. Their voice is not affected.", FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
        foreach (var sound in sounds.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 6, RowSpacing = 2 };
            var text = new StackPanel { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = sound.Name, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis, Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
            text.Children.Add(new TextBlock { Text = (sound.Available ? "" : "downloading\u2026 ") + $"{(_session.IsMine(sound) ? "You" : sound.OwnerName)} \u00B7 {sound.Duration.TotalSeconds:0.#} s", FontSize = 12, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
            row.Children.Add(text);
            var play = new Avalonia.Controls.Button { Content = "Play", Padding = new Avalonia.Thickness(14, 8), IsEnabled = sound.Available };
            play.Classes.Add("primary");
            play.Click += (_, _) =>
            {
                if (!_session.PlaySound(chat, sound.Id)) chat.Status = "Join voice (and don't be deafened) to play sounds";
            };
            Grid.SetColumn(play, 1);
            row.Children.Add(play);

            var tools = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
            Avalonia.Controls.Button Tool(string label, Action click, bool enabled = true, bool danger = false)
            {
                var button = new Avalonia.Controls.Button { Content = label, FontSize = 13, Padding = new Avalonia.Thickness(10, 6), IsEnabled = enabled, Background = Avalonia.Media.Brushes.Transparent };
                if (danger) button.Foreground = Yaparr.AndroidApp.Theme.Brush("Bad");
                button.Click += (_, _) => click();
                return button;
            }
            tools.Children.Add(Tool("Preview", () =>
            {
                try { if (!_session.Preview(chat, sound)) chat.Status = "That sound has not finished arriving"; }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException) { chat.Status = "Couldn't play the sound: " + ex.Message; }
            }, sound.Available));
            if (_session.CanRenameSound(chat, sound))
                tools.Children.Add(Tool("Rename", () => AskText("A new name for the sound:", sound.Name, name =>
                {
                    try { _session?.RenameSound(chat, sound, name); }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException) { chat.Status = ex.Message; }
                }, maxLength: 30)));
            if (_session.CanRemoveSound(chat, sound))
                tools.Children.Add(Tool("Remove", () => Ask($"Remove \"{sound.Name}\" from the soundboard for everyone?", "Remove", () =>
                {
                    try { _session?.RemoveSound(chat, sound); }
                    catch (InvalidOperationException ex) { chat.Status = ex.Message; }
                    return Task.CompletedTask;
                }), danger: true));
            Grid.SetRow(tools, 1);
            Grid.SetColumnSpan(tools, 2);
            row.Children.Add(tools);
            SoundList.Children.Add(row);
        }
    }

    // A tap on someone in the voice bar: silence the sounds they play from the soundboard (their voice stays), or hear them again.
    private void VoiceMemberTapped(object? sender, TappedEventArgs e)
    {
        if (_session == null || sender is not Control { DataContext: VoiceMember { IsSelf: false } member }) return;
        // The call is on another of your devices: the person's volume there is what can be changed.
        if (_current is { CanControlOther: true }) { OpenPersonPanel(member); return; }
        ActionList.Children.Clear();
        ActionTitle.Text = member.Name;
        AddAction(member.SoundsSilenced ? "Hear the sounds they play again" : "Silence the sounds they play", () => _session.SetSoundsSilenced(member.Account, !member.SoundsSilenced));
        ActionPanel.IsVisible = true;
    }

    private void SilenceClicked(object? sender, RoutedEventArgs e) => _session?.SilenceSounds(SilenceCheck.IsChecked == true);

    private void SoundCloseClicked(object? sender, RoutedEventArgs e) => SoundPanel.IsVisible = false;

    private async void AddSoundClicked(object? sender, RoutedEventArgs e)
    {
        if (_current == null || _session == null || MainActivity.Instance is not { } activity) return;
        var chat = _current;
        var picked = await activity.PickBytesAsync("audio/*", 30 * 1024 * 1024);
        if (picked is not { } file) return;
        SoundDraft draft;
        try { draft = await _session.ReadSoundAsync(file.Bytes); }
        catch (ArgumentException ex) { chat.Status = ex.Message; return; }
        var name = System.IO.Path.GetFileNameWithoutExtension(file.Name).Trim();
        if (name.Length > 30) name = name[..30];
        if (name.Length == 0) name = "Sound";
        if (draft.Seconds > SoundClip.MaxSeconds) AskSoundStart(chat, draft, name, "0");
        else NameSound(chat, draft, 0, name);
    }

    // A file longer than a sound can be: where in it the kept part starts.
    private void AskSoundStart(Chat chat, SoundDraft draft, string name, string initial)
    {
        AskText($"This file is {draft.Seconds:0.#} seconds and a sound is at most {SoundClip.MaxSeconds}. Where should it start, in seconds (0 to {draft.LatestStart:0.#})?", initial, text =>
        {
            if (!double.TryParse(text.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var start) || start < 0 || start > draft.LatestStart)
            {
                chat.Status = $"Choose a start between 0 and {draft.LatestStart:0.#} seconds";
                AskSoundStart(chat, draft, name, text);
                return;
            }
            NameSound(chat, draft, start, name);
        }, maxLength: 7);
    }

    // The name, with a way to hear the sound first (only on this phone) before it goes on the soundboard.
    private void NameSound(Chat chat, SoundDraft draft, double start, string name)
    {
        AskText("A name for the sound:", name, label =>
        {
            try
            {
                _session!.AddSound(chat, draft.Clip(start), label);
                ShowSounds();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { chat.Status = ex.Message; }
        }, alternative: "Play it first (only you hear it)", chosen: () =>
        {
            var typed = (PromptBox.Text ?? "").Trim();
            try { _session!.Preview(draft.Clip(start)); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or IOException) { chat.Status = "Couldn't play the sound: " + ex.Message; }
            NameSound(chat, draft, start, typed.Length > 0 ? typed : name);
        });
    }

    // ---- settings ----

    private bool _loadingSettings;

    private void ApplyTheme()
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = _settings.Theme switch { "Light" => Avalonia.Styling.ThemeVariant.Light, "Dark" => Avalonia.Styling.ThemeVariant.Dark, _ => Avalonia.Styling.ThemeVariant.Default };
    }

    private void ShowTheme()
    {
        foreach (var button in new[] { ThemeSystem, ThemeLight, ThemeDark })
        {
            bool on = (string?)button.Tag == _settings.Theme;
            button.Background = on ? Yaparr.AndroidApp.Theme.Brush("Accent") : Avalonia.Media.Brushes.Transparent;
            button.Foreground = on ? Avalonia.Media.Brushes.White : Yaparr.AndroidApp.Theme.Brush("Ink");
        }
    }

    private void SettingsClicked(object? sender, RoutedEventArgs e)
    {
        _loadingSettings = true;
        SettingsName.Text = _settings.DisplayName ?? "";
        SettingsNote.Text = "";
        ShowMyPicture();
        ShowMyProfile();
        AlwaysOnCheck.IsChecked = _settings.VoiceAlwaysOn;
        SensitivitySlider.Value = _settings.VoiceSensitivity;
        VolumeSlider.Value = _settings.VoiceOutputVolume;
        AutoVolumeCheck.IsChecked = _settings.VoiceAutomaticVolume;
        NoiseRemovalCheck.IsChecked = _settings.VoiceNoiseRemoval;
        // Only where its library loads. The first look loads it, which is not for this thread.
        Task.Run(() =>
        {
            bool available = Yaparr.Voice.DeepFilter.DeepFilterDenoiser.IsAvailable(out _);
            Dispatcher.UIThread.Post(() => AdvancedNoisePanel.IsVisible = available);
        });
        AdvancedNoiseCheck.IsChecked = _settings.UsesAdvancedNoiseSuppression;
        AdvancedNoiseCheck.IsEnabled = _settings.VoiceNoiseRemoval;
        LinkPreviewCheck.IsChecked = _settings.LinkPreviews;
        TypingCheck.IsChecked = _settings.TypingIndicators;
        RelayCheck.IsChecked = _settings.RelayForOthers;
        FriendRelayCheck.IsChecked = _settings.RelayForFriends;
        ShowRelaying();
        LoadNetworkOptions();
        ShowMyDevices();
        ShowLockState();
        ReadReceiptsCheck.IsChecked = _session?.Node?.ReadReceipts == true;
        ReadReceiptsCheck.IsEnabled = _session?.Node != null;
        RequirePostQuantumCheck.IsChecked = _settings.RequirePostQuantum;
        NotifyCheck.IsChecked = _settings.NotifyMessages;
        BackgroundCheck.IsChecked = _settings.BackgroundConnection;
        bool canService = OperatingSystem.IsAndroidVersionAtLeast(26);
        BackgroundCheck.IsVisible = BackgroundNote.IsVisible = BackgroundLearn.IsVisible = BatteryButton.IsVisible = canService;
        NotificationNote.Text = "";
        FillServerForm();
        ShowPush();
        VersionText.Text = "Yaparr " + AppVersion();
        ShowLogSettings();
        UpdateCheck.IsChecked = _settings.CheckForUpdates;
        ShowUpdateState();
        _loadingSettings = false;
        ShowTheme();
        ShowOnly(SettingsPanel);
        ResetSettingsSections();
    }

    private static string AppVersion()
    {
        try
        {
            var context = Android.App.Application.Context;
            return context.PackageManager?.GetPackageInfo(context.PackageName ?? "", 0)?.VersionName ?? "";
        }
        catch (Exception ex) when (ex is Android.Content.PM.PackageManager.NameNotFoundException or Java.Lang.RuntimeException) { return ""; }
    }

    private void SettingsBackClicked(object? sender, RoutedEventArgs e)
    {
        if (!_settingsFromShortcut && SettingsBackToList()) return;
        _data.SaveSettings(_settings);
        ShowOnly(ListPanel);
    }

    // Your picture at the top of the chat list and in the settings: the picture itself, or your coloured initial.
    private void ShowMyFace()
    {
        var name = _settings.DisplayName ?? "";
        var picture = _session?.MyAvatar != null ? AvatarBrushes.For(_session.MyAccountId) : null;
        MyPicture.Background = ListPicture.Background = picture ?? Yaparr.AndroidApp.Theme.TintFor(name);
        MyPictureInitial.Text = ListPictureInitial.Text =
            picture != null || name.Length == 0 ? "" : new System.Globalization.StringInfo(name).SubstringByTextElements(0, 1).ToUpperInvariant();
    }

    // The picture on the chat list opens your profile. Back from there returns to the chats, not to the list of settings.
    private void ProfileShortcutClicked(object? sender, RoutedEventArgs e)
    {
        SettingsClicked(sender, e);
        _settingsFromShortcut = true;
        OpenSettingsSection("you");
    }

    private void ShowMyPicture()
    {
        ShowMyFace();
        RemovePictureButton.IsVisible = _session?.MyAvatar != null;
        MyIdText.Text = _session?.MyAccountId ?? "Shown once Yaparr has started.";
        MyIdNote.Text = "";
        TapShareButton.IsVisible = MainActivity.Instance?.CanTapShare == true;
    }

    private const string TapShareWaiting = "Ready. Hold the backs of the two phones together. Theirs needs to be unlocked with NFC on; it does not need Yaparr yet.";

    private void TapShareClicked(object? sender, RoutedEventArgs e)
    {
        if (_session?.MyAccountId is not { } id || MainActivity.Instance is not { } activity) { MyIdNote.Text = "Wait until Yaparr is connected."; return; }
        if (!activity.StartTapShare(DeepLink.ChatLink(id)))
        {
            MyIdNote.Text = "NFC is off. Turn it on, then come back and tap again.";
            activity.OpenNfcSettings();
            return;
        }
        MyIdNote.Text = "";
        TapShareText.Text = TapShareWaiting;
        TapSharePanel.IsVisible = true;
    }

    private void TapShareDoneClicked(object? sender, RoutedEventArgs e) => EndTapShare();

    private void OnTapShared()
    {
        if (TapSharePanel.IsVisible) TapShareText.Text = "Sent. Their phone has your link and will offer to add you as a friend.";
    }

    private void EndTapShare()
    {
        MainActivity.Instance?.StopTapShare();
        TapSharePanel.IsVisible = false;
    }

    // A link, not the bare ID: whoever gets it can tap it to open Yaparr and send you a friend request.
    private void ShareMyIdClicked(object? sender, RoutedEventArgs e)
    {
        if (_session?.MyAccountId is not { } id || MainActivity.Instance is not { } activity) { MyIdNote.Text = "Wait until Yaparr is connected."; return; }
        MyIdNote.Text = activity.ShareText($"Add me as a friend on Yaparr: {DeepLink.ChatLink(id)}", "Share your ID") ? "" : "No app on this phone can share it. Use Copy ID.";
    }

    private async void CopyMyIdClicked(object? sender, RoutedEventArgs e)
    {
        if (_session?.MyAccountId is not { } id || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(id);
        MyIdNote.Text = "Copied.";
    }

    private async void ChoosePictureClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || MainActivity.Instance is not { } activity) { SettingsNote.Text = "Wait until Yaparr is connected."; return; }
        var picked = await activity.PickPictureAsync();
        if (picked is not { } file) return;
        try
        {
            _session.SetAvatar(file.Bytes);
            SettingsNote.Text = "Your picture is set.";
        }
        catch (ArgumentException ex) { SettingsNote.Text = ex.Message; }
        ShowMyPicture();
    }

    private void RemovePictureClicked(object? sender, RoutedEventArgs e)
    {
        _session?.SetAvatar(null);
        SettingsNote.Text = "Your picture is removed.";
        ShowMyPicture();
    }

    // ---- your bio, links, status and Do Not Disturb ----

    private void ShowMyProfile()
    {
        if (_session == null) return;
        var profile = _session.MyProfile;
        var status = _session.MyStatus;
        StatusEmojiBox.Text = status.Emoji;
        StatusTextBox.Text = status.Text;
        DoNotDisturbCheck.IsChecked = status.Dnd;
        BioBox.Text = profile.Bio;
        LinkBox1.Text = profile.Links.ElementAtOrDefault(0) ?? "";
        LinkBox2.Text = profile.Links.ElementAtOrDefault(1) ?? "";
        LinkBox3.Text = profile.Links.ElementAtOrDefault(2) ?? "";
    }

    // Someone's profile arrived, or yours changed on another device: the open list of people is read again, and so is the form unless it is being typed in.
    private void OnProfilesChanged()
    {
        if (PeoplePanel.IsVisible && _current != null && _session != null) PeopleList.ItemsSource = _session.PeopleOf(_current);
        if (_session == null) return;
        DoNotDisturbCheck.IsChecked = _session.MyStatus.Dnd;
        if (!BioBox.IsFocused && !StatusTextBox.IsFocused && !StatusEmojiBox.IsFocused && !LinkBox1.IsFocused && !LinkBox2.IsFocused && !LinkBox3.IsFocused) ShowMyProfile();
    }

    private void SaveProfileClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null) { ProfileNote.Text = "Wait until Yaparr is connected."; return; }
        var links = ProfileText.ParseLinks(new[] { LinkBox1.Text, LinkBox2.Text, LinkBox3.Text });
        var bad = links.FirstOrDefault(l => !ChatNode.IsProfileLink(l));
        if (bad != null) { ProfileNote.Text = $"“{bad}” is not a web address that can be shown (http or https, no spaces)."; return; }
        try
        {
            _session.SetProfileAndStatus(new UserProfile((BioBox.Text ?? "").Trim(), links),
                new UserStatus((StatusTextBox.Text ?? "").Trim(), (StatusEmojiBox.Text ?? "").Trim(), DoNotDisturbCheck.IsChecked == true));
            ProfileNote.Text = "Saved. The people in your rooms will see it.";
        }
        catch (ArgumentException ex) { ProfileNote.Text = ex.Message; }
        ShowMyProfile();
    }

    private void ClearProfileClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null) { ProfileNote.Text = "Wait until Yaparr is connected."; return; }
        _session.SetProfileAndStatus(new UserProfile("", Array.Empty<string>()), new UserStatus());
        ProfileNote.Text = "Cleared. Nothing is shared.";
        ShowMyProfile();
    }

    private void DoNotDisturbClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null) { DoNotDisturbCheck.IsChecked = false; ProfileNote.Text = "Wait until Yaparr is connected."; return; }
        bool on = DoNotDisturbCheck.IsChecked == true;
        _session.SetDoNotDisturb(on);
        ProfileNote.Text = on ? "Do Not Disturb is on, on all your devices." : "Do Not Disturb is off.";
    }

    private void SaveNameClicked(object? sender, RoutedEventArgs e)
    {
        var name = (SettingsName.Text ?? "").Trim();
        if (name.Length == 0) { SettingsNote.Text = "Enter a name."; return; }
        try
        {
            if (_session != null) _session.Rename(name);
            else { _settings.DisplayName = name; _data.SaveSettings(_settings); }
            SettingsNote.Text = "Saved.";
        }
        catch (ArgumentException ex) { SettingsNote.Text = ex.Message; }
    }

    private void ThemeClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Avalonia.Controls.Button { Tag: string theme }) return;
        _settings.Theme = theme;
        _data.SaveSettings(_settings);
        ApplyTheme();
        ShowTheme();
    }

    // Android 13 and newer must be asked before a notification can show; the person can still say no (or have turned them off), which is said.
    private async Task<bool> EnsureNotificationsAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || MainActivity.Instance is not { } activity) return false;
        bool allowed = await activity.RequestNotificationsAsync();
        if (!allowed) NotificationNote.Text = "Android is not letting Yaparr show notifications. Turn them on for Yaparr in the phone's settings.";
        return allowed;
    }

    private async void NotificationSettingChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.NotifyMessages = NotifyCheck.IsChecked == true;
        _settings.BackgroundConnection = BackgroundCheck.IsChecked == true;
        _data.SaveSettings(_settings);
        NotificationNote.Text = "";
        if (_settings.NotifyMessages || _settings.BackgroundConnection) await EnsureNotificationsAsync();
        if (MainActivity.Instance is { } activity) AppHost.UpdateService(activity);
    }

    private async void TestNotificationClicked(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) { NotificationNote.Text = "Notifications need Android 8 or newer."; return; }
        if (!await EnsureNotificationsAsync()) return;
        NotificationNote.Text = "Sent. Put the phone to sleep or leave the app to see it on the lock screen too.";
        Notifier.Test(Android.App.Application.Context);
    }

    private void BatteryClicked(object? sender, RoutedEventArgs e) => MainActivity.Instance?.OpenBatterySettings();

    private void RequirePostQuantumChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.RequirePostQuantum = RequirePostQuantumCheck.IsChecked == true;
        _data.SaveSettings(_settings);
        _session?.SetRequirePostQuantum(_settings.RequirePostQuantum);
    }

    private void ShowRelaying()
    {
        RelayPausedText.Text = _session?.RelayPausedBecause;
        RelayPausedText.IsVisible = RelayPausedText.Text != null;
    }

    private void RelayChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.RelayForOthers = RelayCheck.IsChecked == true;
        _settings.RelayForFriends = FriendRelayCheck.IsChecked == true;
        _data.SaveSettings(_settings);
        _session?.UpdateRelaying();
    }

    private void TypingChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.TypingIndicators = TypingCheck.IsChecked == true;
        _data.SaveSettings(_settings);
        if (_session?.Node is { } node) node.TypingIndicators = _settings.TypingIndicators;
    }

    // Read receipts are a setting of the account (ChatNode.ReadReceipts), not of this phone: the node keeps it and tells your other devices.
    private void ReadReceiptsChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings || _session is not { Node: { } node } session) return;
        node.SetReadReceipts(ReadReceiptsCheck.IsChecked == true);
        session.RefreshTheyRead();
    }

    private void LinkPreviewChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.LinkPreviews = LinkPreviewCheck.IsChecked == true;
        _data.SaveSettings(_settings);
    }

    // Opening a link is a choice: the card is the sender's description, so the address it really goes to is shown first.
    private void CardTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not Line { Card: { } card }) return;
        e.Handled = true;
        OpenLink(card.Url);
    }

    // A web address in the words of a message was tapped.
    private void MessageLinkTapped(object? sender, LinkTappedEventArgs e)
    {
        OpenLink(e.Url);
    }

    private void OpenLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        Ask(url + "\n\nIt opens in your browser, and the site will see your address.", "Open", async () =>
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher) await launcher.LaunchUriAsync(uri);
        });
    }

    private void VoiceSettingChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.VoiceAlwaysOn = AlwaysOnCheck.IsChecked == true;
        _settings.VoiceAutomaticVolume = AutoVolumeCheck.IsChecked == true;
        _settings.VoiceNoiseRemoval = NoiseRemovalCheck.IsChecked == true;
        AdvancedNoiseCheck.IsEnabled = _settings.VoiceNoiseRemoval;
        // Only a choice is saved: until there is one, the setting stays as it comes.
        if (AdvancedNoiseCheck.IsChecked == true != _settings.UsesAdvancedNoiseSuppression) _settings.VoiceAdvancedNoiseSuppression = AdvancedNoiseCheck.IsChecked == true;
        _data.SaveSettings(_settings);
        _session?.ApplyVoiceSettings();
    }

    // A slider makes many changes a second: they are kept in memory and a call hears them at once; the file is written when the finger lifts.
    private void VoiceSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.VoiceSensitivity = (int)Math.Round(SensitivitySlider.Value);
        _settings.VoiceOutputVolume = (int)Math.Round(VolumeSlider.Value);
        _session?.ApplyVoiceSettings();
    }

    private void VoiceSliderReleased(object? sender, PointerCaptureLostEventArgs e) => _data.SaveSettings(_settings);

    // ---- backup and restore ----

    // A backup is a copy of everything Yaparr keeps for you; Android's "save as" asks where to put it.
    private void BackupClicked(object? sender, RoutedEventArgs e)
    {
        if (MainActivity.Instance is not { } activity) return;
        Ask("A backup holds your private identity key, your room keys and your message history. Anyone with the file can pretend to be you and read your rooms, so keep it somewhere safe.\n\n" +
            "To bring it back, choose Restore a backup on the first screen of a phone with no account. That phone becomes another device of your account, so this one can carry on being used alongside it.",
            "Back up", async () =>
            {
                string temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yaparr-backup-" + Guid.NewGuid().ToString("N") + ".zip");
                try
                {
                    _data.SaveSettings(_settings);
                    await Task.Run(() => _data.ExportProfile(temp));
                    var bytes = await Task.Run(() => File.ReadAllBytes(temp));
                    var name = $"Yaparr-backup-{_settings.DisplayName}-{DateTime.Now:yyyyMMdd}.zip";
                    SettingsNote.Text = await activity.SaveFileAsync(bytes, name, "application/zip") ? "Backup saved." : "Backup not saved.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException)
                {
                    SettingsNote.Text = "Backup failed: " + ex.Message;
                }
                finally { try { File.Delete(temp); } catch (IOException) { } }
            });
    }

    // On the first screen only, where there is no account yet, so nothing is replaced.
    private async void RestoreClicked(object? sender, RoutedEventArgs e)
    {
        if (MainActivity.Instance is not { } activity || _data.HasIdentity) return;
        // Any type: a locked backup (.yapbak) has no type the chooser knows to offer under "zip".
        var path = await activity.PickFileAsync("*/*");
        if (path == null) { ExistingStatus.Text = "No backup chosen."; return; }
        try
        {
            string staging;
            try { staging = await StageBackupFileAsync(path, ExistingStatus); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                ExistingStatus.Text = ex.Message;
                return;
            }
            if (staging.Length == 0) return;     // a locked backup, and the person backed out of its code
            try { await Task.Run(() => _data.ApplyStagedProfile(staging)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ExistingStatus.Text = "Restoring failed: " + ex.Message;
                return;
            }
            ExistingStatus.Text = "Your account is back. Yaparr is starting again.";
            await Task.Delay(1200);
            activity.RestartApp();
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    // ---- the connection check ----

    private NetworkCheckReport? _networkReport;
    private bool _checkingNetwork;

    private async void NetworkClicked(object? sender, RoutedEventArgs e)
    {
        NetworkPanel.IsVisible = true;
        await RunNetworkCheckAsync();
    }

    // Yaparr Cloud acting as the gateway (this network blocks UDP): said under the Network heading in the settings, and live.
    private void ShowGateway()
    {
        var state = _session?.GatewayState ?? Yaparr.Vpn.VpnState.Disconnected;
        var note = Yaparr.Chat.ChatNode.GatewayNote(state);
        GatewayBanner.IsVisible = note != null;
        GatewayBannerTitle.Text = state == Yaparr.Vpn.VpnState.Connected ? "Yaparr Cloud is acting as your gateway" : "Connecting to Yaparr Cloud\u2026";
        GatewayBannerText.Text = note ?? "";
        GatewayBanner.BorderBrush = state == Yaparr.Vpn.VpnState.Connected ? Yaparr.AndroidApp.Theme.Brush("Good") : Yaparr.AndroidApp.Theme.Brush("Warn");
    }

    private async void NetworkAgainClicked(object? sender, RoutedEventArgs e) => await RunNetworkCheckAsync();

    private async Task RunNetworkCheckAsync()
    {
        if (_checkingNetwork) return;
        _checkingNetwork = true;
        NetworkAgain.IsEnabled = NetworkCopy.IsEnabled = false;
        NetworkSummary.Text = "Checking\u2026";
        NetworkList.Children.Clear();
        try
        {
            if (_session == null) throw new InvalidOperationException("Yaparr has not started yet.");
            _networkReport = await _session.CheckNetworkAsync();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or OperationCanceledException)
        {
            _networkReport = null;
            NetworkSummary.Text = "The check could not finish: " + ex.Message;
            NetworkAgain.IsEnabled = true;
            _checkingNetwork = false;
            return;
        }
        NetworkSummary.Text = _networkReport.Summary;
        foreach (var item in _networkReport.Items)
        {
            var color = item.Level switch
            {
                CheckLevel.Ok => Yaparr.AndroidApp.Theme.Brush("Good"),
                CheckLevel.Info => Yaparr.AndroidApp.Theme.Brush("Muted"),
                CheckLevel.Warning => Yaparr.AndroidApp.Theme.Brush("Warn"),
                _ => Yaparr.AndroidApp.Theme.Brush("Bad"),
            };
            var glyph = item.Level switch { CheckLevel.Ok => "\u2713", CheckLevel.Info => "\u2022", CheckLevel.Warning => "!", _ => "\u2715" };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            row.Children.Add(new TextBlock { Text = glyph, Foreground = color, FontWeight = Avalonia.Media.FontWeight.Bold, FontSize = 16, Width = 18, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = item.Title, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
            text.Children.Add(new TextBlock { Text = item.Detail, FontSize = 13, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            NetworkList.Children.Add(row);
        }
        AddPeopleHealth();
        NetworkAgain.IsEnabled = NetworkCopy.IsEnabled = true;
        _checkingNetwork = false;
    }

    // "Why can't I hear them?": under the check, how each person is reached with a plain-language diagnosis, and a button to ask a member to carry
    // the connection when one can. The same figures as Settings > Network on the computer; there is no room graph here, only the warning for a split room.
    private void AddPeopleHealth()
    {
        if (_session?.Node is not { } node) return;
        var health = node.GetNetworkHealth();
        if (health.Count > 0)
            NetworkList.Children.Add(new TextBlock { Text = "People", FontWeight = Avalonia.Media.FontWeight.Bold, FontSize = 16, Margin = new Avalonia.Thickness(0, 8, 0, 0), Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
        foreach (var (h, d) in health.OrderByDescending(x => x.Diagnosis.Level).ThenBy(x => x.Health.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var color = d.Level switch
            {
                CheckLevel.Ok => Yaparr.AndroidApp.Theme.Brush("Good"),
                CheckLevel.Info => Yaparr.AndroidApp.Theme.Brush("Muted"),
                CheckLevel.Warning => Yaparr.AndroidApp.Theme.Brush("Warn"),
                _ => Yaparr.AndroidApp.Theme.Brush("Bad"),
            };
            var glyph = d.Level switch { CheckLevel.Ok => "\u2713", CheckLevel.Info => "\u2022", CheckLevel.Warning => "!", _ => "\u2715" };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            row.Children.Add(new TextBlock { Text = glyph, Foreground = color, FontWeight = Avalonia.Media.FontWeight.Bold, FontSize = 16, Width = 18, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top });
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = h.Name, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
            var detail = d.Text + (h.RttMs is { } rtt ? $" Round trip {rtt:0} ms." : "");
            text.Children.Add(new TextBlock { Text = detail, FontSize = 13, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
            if (d.Fix == HealthFix.RelayViaMember && h.RelayOptions is { Count: > 0 } options)
            {
                var via = options[0];
                var button = new Avalonia.Controls.Button { Content = $"Ask {via.Name} to relay", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, Margin = new Avalonia.Thickness(0, 4, 0, 0) };
                var status = new TextBlock { FontSize = 13, TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") };
                button.Click += async (_, _) =>
                {
                    button.IsEnabled = false;
                    status.IsVisible = true;
                    status.Text = "Trying\u2026";
                    try { status.Text = RelayRequestText.Describe(await node.RequestRelayAsync(h.Id, via.Id), via.Name); }
                    catch (OperationCanceledException) { status.Text = "Cancelled."; }
                    finally { button.IsEnabled = true; }
                };
                text.Children.Add(button);
                text.Children.Add(status);
            }
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            NetworkList.Children.Add(row);
        }
        foreach (var room in node.Rooms)
        {
            if (node.GetRoomGraph(room.RoomId) is not { Nodes.Count: > 1 } graph) continue;
            NetworkList.Children.Add(new TextBlock { Text = "Room: " + room.Name, FontWeight = Avalonia.Media.FontWeight.Bold, FontSize = 16, Margin = new Avalonia.Thickness(0, 8, 0, 0), Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
            NetworkList.Children.Add(new TextBlock { Text = graph.Describe(), FontSize = 13, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = graph.IsSplit ? Yaparr.AndroidApp.Theme.Brush("Warn") : Yaparr.AndroidApp.Theme.Brush("Muted") });
            NetworkList.Children.Add(DrawRoomGraph(graph));
        }
    }

    // The members on a circle with this device at the top and a line for each connection; members cut off from this device are orange.
    private static Avalonia.Controls.Canvas DrawRoomGraph(RoomGraph graph)
    {
        const double W = 320, H = 220, R = 13;
        var canvas = new Avalonia.Controls.Canvas { Width = W, Height = H, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        var order = graph.Nodes.OrderByDescending(n => n.IsSelf).ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var withUs = graph.Groups.Count > 0 ? graph.Groups[0].Select(n => n.Id).ToHashSet() : new HashSet<PeerId>();
        var at = new Dictionary<PeerId, Avalonia.Point>();
        for (int i = 0; i < order.Count; i++)
        {
            double angle = -Math.PI / 2 + 2 * Math.PI * i / order.Count;
            at[order[i].Id] = new Avalonia.Point(W / 2 + (W / 2 - 55) * Math.Cos(angle), H / 2 + (H / 2 - 30) * Math.Sin(angle));
        }
        foreach (var e in graph.Edges)
            if (at.TryGetValue(e.A, out var a) && at.TryGetValue(e.B, out var b))
                canvas.Children.Add(new Avalonia.Controls.Shapes.Line { StartPoint = a, EndPoint = b, Stroke = Yaparr.AndroidApp.Theme.Brush("Muted"), StrokeThickness = 1.5 });
        foreach (var n in order)
        {
            var p = at[n.Id];
            var dot = new Avalonia.Controls.Shapes.Ellipse
            {
                Width = R * 2, Height = R * 2,
                Fill = n.IsSelf ? Yaparr.AndroidApp.Theme.Brush("Accent") : withUs.Contains(n.Id) ? Yaparr.AndroidApp.Theme.Brush("Good") : Yaparr.AndroidApp.Theme.Brush("Warn"),
            };
            Avalonia.Controls.Canvas.SetLeft(dot, p.X - R);
            Avalonia.Controls.Canvas.SetTop(dot, p.Y - R);
            canvas.Children.Add(dot);
            var label = new TextBlock { Text = n.Name, FontSize = 12, MaxWidth = 100, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis, Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") };
            label.Measure(Avalonia.Size.Infinity);
            Avalonia.Controls.Canvas.SetLeft(label, Math.Clamp(p.X - label.DesiredSize.Width / 2, 0, W - label.DesiredSize.Width));
            Avalonia.Controls.Canvas.SetTop(label, p.Y + R + 1);
            canvas.Children.Add(label);
        }
        return canvas;
    }

    private async void NetworkCopyClicked(object? sender, RoutedEventArgs e)
    {
        if (_networkReport == null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var lines = _networkReport.Items.Select(i => $"[{i.Level}] {i.Title}: {i.Detail}");
        await clipboard.SetTextAsync(_networkReport.Summary + Environment.NewLine + string.Join(Environment.NewLine, lines));
        NetworkSummary.Text = _networkReport.Summary + "  (copied)";
    }

    private void NetworkCloseClicked(object? sender, RoutedEventArgs e) => NetworkPanel.IsVisible = false;

    private async void DiagnosticsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(_session.Diagnostics());
        var note = "Copied who this phone is connected to and what it has been doing. Paste it where you are reporting the problem.";
        ListStatus.Text = note;
        SettingsNote.Text = note;
    }

    // The + button: first a room or a person, then (for a room) make one or join one, then only the fields that needs.
    private enum AddMode { Create, Join, Direct }

    private AddMode _addMode;

    private void AddClicked(object? sender, RoutedEventArgs e)
    {
        ActionTitle.Text = "Start a chat";
        ActionList.Children.Clear();
        AddAction("Room", ShowRoomChoice);
        AddAction("Direct chat", () => ShowAdd(AddMode.Direct));
        AddAction("Group chat", ShowNewGroupChat);
        ActionPanel.IsVisible = true;
    }

    private void ShowRoomChoice()
    {
        ActionTitle.Text = "Room";
        ActionList.Children.Clear();
        AddAction("Create a room", () => ShowAdd(AddMode.Create));
        AddAction("Join a room", () => ShowAdd(AddMode.Join));
        ActionPanel.IsVisible = true;
    }

    // One small form for what was chosen: a name to make a room, a name and an invite to join one, an ID for a person.
    private void ShowAdd(AddMode mode)
    {
        _addMode = mode;
        _addAsFriend = false;
        PersonGoButton.Content = "Open the chat";
        AddStatus.Text = "";
        bool room = mode != AddMode.Direct;
        AddTitle.Text = mode switch { AddMode.Create => "Create a room", AddMode.Join => "Join a room", _ => "Direct chat" };
        AddHint.Text = mode switch
        {
            AddMode.Create => "Name it, then share its invite with the people you want in it.",
            AddMode.Join => "Paste the invite you were given and name the room. Only you see the name.",
            _ => "Enter the ID of the person you want to write to.",
        };
        RoomNameBox.IsVisible = room;
        RoomInviteBox.IsVisible = mode == AddMode.Join;
        RoomGoButton.IsVisible = room;
        RoomGoButton.Content = mode == AddMode.Join ? "Join the room" : "Create the room";
        PersonBox.IsVisible = !room;
        PersonGoButton.IsVisible = !room;
        AddPanel.IsVisible = true;
        (room ? (mode == AddMode.Join ? RoomInviteBox : RoomNameBox) : PersonBox).Focus();
    }

    private void AddCloseClicked(object? sender, RoutedEventArgs e)
    {
        AddPanel.IsVisible = false;
        _ = HandleLinksAsync();
    }

    private void OverlayBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        // Only a press on the dimmed background closes it, not one on the card.
        if (e.Source == sender && sender is Control c) c.IsVisible = false;
    }

    private async void RoomGoClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { Started: true } session) { AddStatus.Text = "Still connecting. Try again in a moment."; return; }
        var label = (RoomNameBox.Text ?? "").Trim();
        var invite = (RoomInviteBox.Text ?? "").Trim();
        // A link that carries the invite works as well as the bare key.
        if (DeepLink.Parse(invite) is { Kind: DeepLinkKind.Join } pasted) invite = pasted.Value;
        if (_addMode == AddMode.Join && invite.Length == 0) { AddStatus.Text = "Paste the invite."; return; }
        if (label.Length == 0) { AddStatus.Text = "Give the room a name."; return; }
        // Making a room never takes an invite, whatever was left in the box.
        if (_addMode == AddMode.Create) invite = "";
        AddStatus.Text = invite.Length > 0 ? "Joining..." : "Making the room...";
        try
        {
            var chat = invite.Length > 0 ? await session.JoinWithInviteAsync(label, invite) : await session.NewRoomAsync(label);
            RoomNameBox.Text = RoomInviteBox.Text = "";
            AddPanel.IsVisible = false;
            OpenChat(chat);
        }
        catch (FormatException) { AddStatus.Text = "That invite does not look right."; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { AddStatus.Text = "Could not join: " + ex.Message; }
    }

    private async void PersonGoClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { Started: true } session) { AddStatus.Text = "Still connecting. Try again in a moment."; return; }
        var text = (PersonBox.Text ?? "").Trim().ToLowerInvariant();
        if (text.Length != 64 || !text.All(Uri.IsHexDigit)) { AddStatus.Text = "An ID is 64 letters and digits (0-9, a-f)."; return; }
        if (text == session.AccountId) { AddStatus.Text = "That is your own ID."; return; }
        AddStatus.Text = "Looking for them. This can take a minute if they just came online...";
        try
        {
            var chat = await session.OpenDirectAsync(new PeerId(text));
            PersonBox.Text = "";
            AddPanel.IsVisible = false;
            bool ask = _addAsFriend;
            _addAsFriend = false;
            PersonGoButton.Content = "Open the chat";
            OpenChat(chat);
            if (ask) AskToBeFriends(chat);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            AddStatus.Text = "Could not reach them: " + ex.Message;
        }
    }

    // ---- a chat ----

    private void OpenChat(Chat chat)
    {
        if (_session == null) return;
        _current = chat;
        chat.ResetEarlier();   // going back starts again each time a chat is opened
        _session.Open(chat);
        ChatPanel.DataContext = chat;
        // Notes to self has nothing to copy, block or leave.
        MenuButton.IsVisible = !chat.IsNotes;
        // New messages scroll the list down, once for each chat.
        if (!_watched.ContainsKey(chat))
        {
            System.Collections.Specialized.NotifyCollectionChangedEventHandler handler = (_, e) => ShownChanged(chat, e);
            _watched[chat] = handler;
            chat.Shown.CollectionChanged += handler;
        }
        SyncDraft();
        ResetJump();
        ShowOnly(ChatPanel);
        ScrollToEnd();
        ShowNewLine(chat);
        // A chat that fits on the screen has no scrolling to do: once it has settled its top counts as reached.
        Avalonia.Threading.DispatcherTimer.RunOnce(() => CheckTopReached(chat), TimeSpan.FromMilliseconds(700));
    }

    private Action? _syncKeyboard, _keyboardUndo;

    private void BackToList()
    {
        _syncKeyboard?.Invoke();
        _session?.Close();
        _current = null;
        ClearReply();
        _named.Clear();
        MentionBar.IsVisible = false;
        ChatPanel.DataContext = null;
        SyncDraft();
        ResetJump();
        ShowOnly(ListPanel);
    }

    private void BackClicked(object? sender, RoutedEventArgs e) => BackToList();

    private void ScrollToEnd() => Dispatcher.UIThread.Post(() =>
    {
        if (_current is { Shown.Count: > 0 } chat) Messages.ScrollIntoView(chat.Shown.Count - 1);
    });

    // The ⋮ menu: a sheet from the bottom with big rows (the same one the long press uses).
    private void MenuClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is { } chat) ShowChatMenu(chat);
    }

    private void ShowChatMenu(Chat chat)
    {
        ActionTitle.Text = chat.Title;
        ActionList.Children.Clear();
        void Add(string label, EventHandler<RoutedEventArgs> click, bool danger = false) => AddAction(label, () => click(null, new RoutedEventArgs()), danger);
        if (chat.IsRoom)
        {
            Add("People", PeopleClicked);
            AddAction("Pinned messages", () => ShowPinnedMessages(chat));
            Add("Rename the room", RenameClicked);
            if (CanManageChannels(chat)) AddAction("Manage channels", () => ShowManageChannels(chat));
            if (_session != null)
                AddAction(_session.NotifiesAll(chat) ? "Notify only for mentions and replies" : "Notify for every message", () =>
                {
                    bool all = !_session!.NotifiesAll(chat);
                    _session.SetNotifiesAll(chat, all);
                    ShowChatNote(chat, all ? "You will be notified of every message here" : "You will be notified of mentions and replies here");
                    if (all) _ = EnsureNotificationsAsync();
                });
            if (_session != null)
                AddAction(_session.IsMuted(chat) ? "Unmute notifications" : "Mute notifications", () =>
                {
                    bool muted = !_session!.IsMuted(chat);
                    _session.SetMuted(chat, muted);
                    ShowChatNote(chat, muted ? "Nothing here will notify you, not even a mention. Messages still count as unread." : "You will be notified here again");
                });
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                AddAction("Sound and vibration…", () => { if (OperatingSystem.IsAndroidVersionAtLeast(26)) Notifier.OwnSound(Android.App.Application.Context, Session.KeyOf(chat), chat.Title); });
            Add("Blocked and banned", BlockedClicked);
            Add("Copy invite link", CopyInviteLinkClicked);
            Add("Copy invite", CopyInviteClicked);
            if (chat.Room is { MyRole: RoomRole.Owner }) AddAction("Replace the room key\u2026", () => ShowReplaceRoomKey(chat));
            Add("Leave the room", LeaveClicked, danger: true);
        }
        else
        {
            if (!chat.IsNotes && chat.Direct is { } friendable && _session is { } friendSession && friendSession.FriendState(friendable.PeerId.Value) is null or FriendStates.AskedYou)
                AddAction("Add friend", () => AskToBeFriends(chat));
            if (!chat.IsNotes && chat.Direct is { } friend && _session is { } unfriendSession && unfriendSession.FriendState(friend.PeerId.Value) == FriendStates.Friends)
                AddAction("Remove friend", () => RemoveFriendClicked(chat));
            if (!chat.IsNotes && chat.Direct != null) AddAction("Invite to a room", () => ChooseRoomToInvite(except: null, async room => await InviteAsync(chat, chat.Title, room)));
            Add("Copy friend link", CopyChatLinkClicked);
            Add("Copy their ID", CopyIdClicked);
            if (!chat.IsNotes && chat.Direct is { } direct && _session?.Node is { } node)
            {
                AddSecurity(node.GetPersonSecurity(direct.PeerId));
                AddCompare(direct.PeerId, chat.Title);
            }
            if (!chat.IsNotes && chat.Direct != null) Add("Delete chat", DeleteChatClicked, danger: true);
            Add("Block this person", BlockDirectClicked, danger: true);
            Add("Blocked and banned", BlockedClicked);
        }
        ActionPanel.IsVisible = true;
    }

    private void ChannelClicked(object? sender, RoutedEventArgs e)
    {
        if (_current == null || sender is not Avalonia.Controls.Button { DataContext: ChannelChip chip }) return;
        _session?.SelectChannel(_current, chip.Id);
        ScrollToEnd();
    }

    // ---- voice ----

    private void VoiceClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is not { IsRoom: true } chat) return;
        VoicePanel.DataContext = chat;
        VoicePanel.IsVisible = true;
    }

    private async void JoinVoiceClicked(object? sender, RoutedEventArgs e)
    {
        var channel = (sender as Control)?.DataContext is VoiceChannelVm vm ? vm.Id : RoomChannels.DefaultVoice;
        VoicePanel.IsVisible = false;
        await JoinVoiceAsync(channel);
    }

    private async void JoinBarClicked(object? sender, RoutedEventArgs e)
    {
        if (_current?.JoinBarChannel is { } channel) await JoinVoiceAsync(channel);
    }

    // The call is on another of your devices: join the same channel here, which takes the call over (that device leaves it).
    private async void MoveHereClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is { OtherCallChannel: { Length: > 0 } channel }) await JoinVoiceAsync(channel);
    }

    // ... and the call on the other device moves to this channel, from here.
    private void SwitchThereClicked(object? sender, RoutedEventArgs e)
    {
        VoicePanel.IsVisible = false;
        if (_current != null && (sender as Control)?.DataContext is VoiceChannelVm vm) _session?.SwitchOtherChannel(_current, vm.Id);
    }

    // Touching a name in the call on your other device: how loud they are there, and silencing them there.
    private string? _personId;
    private bool _loadingPerson, _personHooked;
    private Avalonia.Threading.DispatcherTimer? _volumeSend;

    private void OpenPersonPanel(VoiceMember member)
    {
        if (_current is not { CanControlOther: true } chat || _session == null || member.IsSelf) return;
        if (!_personHooked)
        {
            _personHooked = true;
            PersonSlider.PropertyChanged += (_, args) => { if (args.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) PersonVolumeChanged(PersonSlider.Value); };
            PersonSilenceCheck.IsCheckedChanged += (_, _) =>
            {
                if (!_loadingPerson && _personId != null && _current != null) _session?.SilenceOnOther(_current, _personId, PersonSilenceCheck.IsChecked == true);
            };
        }
        var (percent, silenced) = _session.OtherMixOf(chat, member.Id);
        _loadingPerson = true;
        _personId = member.Id;
        PersonTitle.Text = member.Name;
        PersonSlider.Value = percent;
        PersonVolumeText.Text = $"Volume on your other device: {percent}%";
        PersonSilenceCheck.IsChecked = silenced;
        _loadingPerson = false;
        PersonPanel.IsVisible = true;
    }

    // The slider is followed as it moves, but only said to the other device once it has rested for a moment (a device takes only so many orders).
    private void PersonVolumeChanged(double value)
    {
        if (_loadingPerson || _personId == null) return;
        PersonVolumeText.Text = $"Volume on your other device: {(int)value}%";
        _volumeSend?.Stop();
        _volumeSend = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _volumeSend.Tick += (timer, _) =>
        {
            ((Avalonia.Threading.DispatcherTimer)timer!).Stop();
            if (_current != null && _personId != null) _session?.SetOtherVolume(_current, _personId, (int)PersonSlider.Value);
        };
        _volumeSend.Start();
    }

    private void PersonCloseClicked(object? sender, RoutedEventArgs e) => PersonPanel.IsVisible = false;

    private Task JoinVoiceAsync(string channel) => _current is { } chat ? JoinVoiceAsync(chat, channel) : Task.CompletedTask;

    private async Task JoinVoiceAsync(Chat chat, string channel)
    {
        if (_session == null || MainActivity.Instance is not { } activity) return;
        // The microphone is asked for the first time someone joins; without it there is no call.
        if (!await activity.RequestMicrophoneAsync())
        {
            ListStatus.Text = "Voice needs the microphone. Allow it for Yaparr in the phone's settings to join a voice channel.";
            chat.Status = "Microphone not allowed";
            return;
        }
        try { _session.JoinVoice(chat, activity, channel); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            chat.Status = "Couldn't open the microphone or speaker";
            ListStatus.Text = $"Couldn't join voice: {ex.Message}";
        }
    }

    private void MuteClicked(object? sender, RoutedEventArgs e) => _session?.ToggleMute();

    // The panel first: the quality and the sound. Then Android asks the person what to share (one app, or the whole screen) in a dialog of its
    // own; the sharing itself carries on in a service, so it goes on while another app is in front.
    private ShareQuality _shareQuality = ShareQuality.Standard;

    private void ShareScreenClicked(object? sender, RoutedEventArgs e)
    {
        if (_current == null || _session == null || ScreenGate.Instance.Blocked) return;
        _shareQuality = ShareQuality.BestFor(_session.UploadBytesPerSecond);
        BuildShareQualityList();
        bool canHearApps = OperatingSystem.IsAndroidVersionAtLeast(29);
        ShareSoundCheck.IsEnabled = canHearApps;
        ShareSoundCheck.IsChecked = canHearApps;
        SharePanel.IsVisible = true;
    }

    private void BuildShareQualityList()
    {
        ShareQualityList.Children.Clear();
        foreach (var quality in ShareQuality.All)
        {
            bool selected = quality == _shareQuality;
            var item = new Avalonia.Controls.Button
            {
                Content = (selected ? "\u25CF   " : "\u25CB   ") + quality.Label,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Padding = new Avalonia.Thickness(14, 12),
                Background = Avalonia.Media.Brushes.Transparent,
                FontWeight = selected ? Avalonia.Media.FontWeight.SemiBold : Avalonia.Media.FontWeight.Normal,
                Foreground = Yaparr.AndroidApp.Theme.Brush(selected ? "Accent" : "Ink"),
            };
            item.Click += (_, _) => { _shareQuality = quality; BuildShareQualityList(); };
            ShareQualityList.Children.Add(item);
        }
        ShareHintText.Text = _shareQuality.Hint(_session?.UploadBytesPerSecond);
    }

    private void ShareCancelClicked(object? sender, RoutedEventArgs e) => SharePanel.IsVisible = false;

    private async void ShareGoClicked(object? sender, RoutedEventArgs e)
    {
        SharePanel.IsVisible = false;
        if (_current is not { } chat || _session == null || MainActivity.Instance is not { } activity) return;
        bool sound = ShareSoundCheck.IsChecked == true;
        // Android calls the permission for capturing audio the microphone's; it is asked for here only when the sound is wanted.
        if (sound && !await activity.RequestMicrophoneAsync())
        {
            sound = false;
            chat.Status = "The sound needs the microphone permission, so only the picture is shared";
        }
        var consent = await activity.RequestScreenCaptureAsync();
        if (consent is not { } agreed) { chat.Status = "Sharing the screen was not allowed"; return; }
        try { _session.StartScreenShare(chat, activity, agreed.ResultCode, agreed.Data, _shareQuality, sound); }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            chat.Status = "Couldn't share the screen: " + ex.Message;
            _session.NoteFailure(LogTrigger.ShareFailed, "could not start sharing the screen: " + ex.Message);
        }
    }

    private void StopShareClicked(object? sender, RoutedEventArgs e) => _session?.StopScreenShare();

    // The camera in a call: asks for the permission the first time, then turns it on (or off).
    private async void CameraClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is not { } chat || _session == null) return;
        if (chat.CameraOn) { _session.StopCamera(); return; }
        if (ScreenGate.Instance.Blocked || MainActivity.Instance is not { } activity) return;
        if (!await activity.RequestCameraAsync()) { ListStatus.Text = "Yaparr needs the camera permission for video calls."; return; }
        try { _session.StartCamera(chat, activity); }
        catch (InvalidOperationException ex) { ListStatus.Text = ex.Message; }
    }

    // Background blur: remembered by the phone, and applied at once when the camera is on.
    private void BlurClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || _current is not { } chat) return;
        _session.SetBlurBackground(!Chat.BlurSetting);
        chat.RaiseBlur();
        if (!chat.CameraOn) ListStatus.Text = Chat.BlurSetting ? "Your background will be blurred when you turn on your camera." : "Background blur is off.";
    }

    private void SwitchCameraClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || MainActivity.Instance is not { } activity) return;
        try { _session.SwitchCamera(activity); }
        catch (InvalidOperationException ex) { ListStatus.Text = ex.Message; }
    }

    // ---- watching a shared screen ----

    private ShareItem? _watchedShare;
    private Chat? _watchedChat;
    private int _pictureWidth, _pictureHeight;
    private bool _watchWired;
    private ScreenWatch? _watch;

    // The picture stopped for a couple of seconds although the watch is still going (the sharer started again, a relay hiccuped, packets were lost): a notice over the
    // last picture until pictures come again, the same as in the computer app (StreamInterruptionWatch). Looked at once a second, by the pictures the decoder has drawn.
    private StreamInterruptionWatch _interruptions = new();
    private readonly DispatcherTimer _interruptionTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _lastDrawn;
    private bool _wasAttached, _connectionLost;

    private void CheckInterruption()
    {
        if (_watch == null) return;
        long now = Environment.TickCount64, drawn = _watch.Stats.Shown;
        _watch.Tick(now);   // judges the picture, and moves to the share's lower stream or back on its own
        if (drawn != _lastDrawn)
        {
            _lastDrawn = drawn;
            if (_interruptions.PictureShown(now).Change == InterruptionChange.Resumed) WatchInterrupted.IsVisible = false;
        }
        // The stream's own check: a parent that has not been heard from for a few seconds is let go and looked for again; that has a notice of its own.
        if (_watch.Attached)
        {
            _wasAttached = true;
            if (_connectionLost) { _connectionLost = false; WatchInterrupted.IsVisible = false; }
        }
        else if (_wasAttached && !_connectionLost)
        {
            _connectionLost = true;
            WatchInterruptedText.Text = "Lost the connection to the screen. Reconnecting\u2026";
            WatchInterrupted.IsVisible = true;
        }
        // Not while a notice of the watch's own is up (it could not start, or it failed), nor while the connection is lost.
        var (change, _) = _interruptions.Tick(now, suppressed: WatchStatus.IsVisible || _connectionLost);
        if (change == InterruptionChange.Interrupted) { WatchInterruptedText.Text = "The stream was interrupted. Reconnecting\u2026"; WatchInterrupted.IsVisible = true; }
        else if (change == InterruptionChange.Cleared && !_connectionLost) WatchInterrupted.IsVisible = false;
    }

    private void WatchClicked(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ShareItem share || _current is not { } chat || _session == null) return;
        _watchedShare = share;
        _watchedChat = chat;
        _pictureWidth = _pictureHeight = 0;
        WatchTitle.Text = share.Name;
        WatchStatus.Text = "Waiting for the picture\u2026";
        WatchStatus.IsVisible = true;
        WatchInterrupted.IsVisible = false;
        if (!_watchWired)
        {
            _watchWired = true;
            _interruptionTimer.Tick += (_, _) => CheckInterruption();
            WatchHost.SurfaceReady += surface => Dispatcher.UIThread.Post(() => BeginWatching(surface));
            WatchHost.SurfaceLost += () => { _watch = null; WatchInterrupted.IsVisible = false; _session?.StopWatching(); };
            WatchArea.SizeChanged += (_, _) => FitWatchHost();
        }
        WatchPanel.IsVisible = true;
        // The surface of an earlier time is still there when the panel was only hidden; the first time Android makes it a moment after the panel shows.
        if (WatchHost.CurrentSurface is { } there) BeginWatching(there);
    }

    private void BeginWatching(Android.Views.Surface surface)
    {
        if (_watchedShare is not { } share || _watchedChat is not { } chat || _session == null || !WatchPanel.IsVisible) return;
        try
        {
            var watch = _session.StartWatching(chat, share, surface);
            _watch = watch;
            _interruptions = new StreamInterruptionWatch();
            _lastDrawn = 0;
            _wasAttached = _connectionLost = false;
            _interruptionTimer.Start();
            watch.PictureSize += (w, h) => Dispatcher.UIThread.Post(() =>
            {
                _pictureWidth = w; _pictureHeight = h;
                WatchStatus.IsVisible = false;
                FitWatchHost();
            });
            watch.Failed += message => Dispatcher.UIThread.Post(() => { WatchStatus.Text = message; WatchStatus.IsVisible = true; });
            WatchLowNotice.IsVisible = false;
            watch.StreamChanged += (stream, reason) => Dispatcher.UIThread.Post(() =>
            {
                if (_watch != watch) return;
                WatchLowNoticeText.Text = "Watching a lower-quality stream: " + reason;
                WatchLowNotice.IsVisible = stream == AppCore.WatchedStream.Low;
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            WatchStatus.Text = "Couldn't watch this screen: " + ex.Message;
            _session?.NoteFailure(LogTrigger.WatchFailed, "could not watch a screen: " + ex.Message);
        }
    }

    // The picture keeps its shape and is as big as the space allows.
    private void FitWatchHost()
    {
        if (_pictureWidth < 1 || _pictureHeight < 1) return;
        var area = WatchArea.Bounds;
        if (area.Width < 1 || area.Height < 1) return;
        double scale = Math.Min(area.Width / _pictureWidth, area.Height / _pictureHeight);
        WatchHost.Width = Math.Max(2, _pictureWidth * scale);
        WatchHost.Height = Math.Max(2, _pictureHeight * scale);
    }

    private void CloseWatch()
    {
        _interruptionTimer.Stop();
        _watch = null;
        WatchInterrupted.IsVisible = false;
        WatchLowNotice.IsVisible = false;
        _session?.StopWatching();
        WatchPanel.IsVisible = false;
        _watchedShare = null;
        _watchedChat = null;
    }

    private void WatchStopClicked(object? sender, RoutedEventArgs e) => CloseWatch();

    private void LeaveVoiceClicked(object? sender, RoutedEventArgs e) => _session?.LeaveVoice();

    private void DeafenClicked(object? sender, RoutedEventArgs e) => _session?.ToggleDeafen();

    // The call is on another of your devices (see Session.ControlOtherCall).
    // Hold to talk on the call of another of your devices: down while the finger is down, and let go when it comes up or the touch is taken away.
    private void RemoteTalkPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_current == null || _session == null) return;
        e.Pointer.Capture(sender as IInputElement);
        _session.StartRemoteTalk(_current);
        e.Handled = true;
    }

    private void RemoteTalkReleased(object? sender, PointerReleasedEventArgs e) => _session?.StopRemoteTalk();

    private void RemoteTalkLost(object? sender, PointerCaptureLostEventArgs e) => _session?.StopRemoteTalk();

    private void RemoteMuteClicked(object? sender, RoutedEventArgs e) { if (_current != null) _session?.ControlOtherCall(_current, CallCommand.Mute); }

    private void RemoteDeafenClicked(object? sender, RoutedEventArgs e) { if (_current != null) _session?.ControlOtherCall(_current, CallCommand.Deafen); }

    private void RemoteLeaveClicked(object? sender, RoutedEventArgs e) { if (_current != null) _session?.ControlOtherCall(_current, CallCommand.Leave); }

    // Where the sound goes: a small window in the middle, as in Android's own call screen, with the one in use marked.
    private void RouteClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        var routes = _session.VoiceRoutes();
        if (routes.Count == 0) return;
        RouteList.Children.Clear();
        foreach (var (route, label, selected) in routes)
        {
            var item = new Avalonia.Controls.Button
            {
                Content = (selected ? "\u25CF   " : "\u25CB   ") + label,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Padding = new Avalonia.Thickness(14, 14),
                Background = Avalonia.Media.Brushes.Transparent,
                FontWeight = selected ? Avalonia.Media.FontWeight.SemiBold : Avalonia.Media.FontWeight.Normal,
                Foreground = Yaparr.AndroidApp.Theme.Brush(selected ? "Accent" : "Ink"),
            };
            item.Click += (_, _) => { _session?.SelectRoute(route); RoutePanel.IsVisible = false; };
            RouteList.Children.Add(item);
        }
        RoutePanel.IsVisible = true;
    }

    // ---- pictures ----

    private Line? _bigLine;

    // ---- replies, mentions and the actions of a message ----

    private Line? _replyTo;
    private readonly Dictionary<string, string> _named = new();   // account -> the name as it was put in the text

    private void StartReply(Line line)
    {
        if (_editing != null) ClearReply();
        _replyTo = line;
        ReplyBarTitle.Text = line.Mine ? "Replying to yourself" : "Replying to " + line.Who;
        ReplyBarText.Text = line.Preview;
        ReplyBar.IsVisible = true;
        InputBox.Focus();
    }

    // Editing: the box holds the words of your own message until they are sent or given up.
    private Line? _editing;

    private void StartEdit(Line line)
    {
        ClearReply();
        _draftBeforeEdit = InputBox.Text;
        _editing = line;
        ReplyBarTitle.Text = "Editing your message. Anyone who saw the old words may keep them.";
        ReplyBarText.Text = line.Preview;
        ReplyBar.IsVisible = true;
        InputBox.Text = line.Text;
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    private void ClearReply()
    {
        // What was being written before the edit comes back.
        if (_editing != null) { _editing = null; InputBox.Text = _draftBeforeEdit ?? ""; _draftBeforeEdit = null; }
        _replyTo = null;
        ReplyBar.IsVisible = false;
    }

    private void CancelReplyClicked(object? sender, RoutedEventArgs e) => ClearReply();

    // A long press on a message: reply, copy, and for an admin delete.
    private void MessageHeld(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || sender is not Control { DataContext: Line line } || _session == null || _current is not { } chat) return;
        e.Handled = true;
        ActionTitle.Text = line.Mine ? "Your message" : line.Who;
        ActionList.Children.Clear();
        // Someone banned from the room is offered nothing that would be sent to it.
        if (!chat.Banned)
        {
            AddAction("React\u2026", () => OpenReact(line));
            AddAction("Reply", () => StartReply(line));
        }
        if (CanForward(line)) AddAction("Forward…", () => ShowForward(chat, line));
        if (line.HasPicture && _session.PictureBytes(line) is { } shelved)
            AddAction("Add to my GIF shelf", () =>
            {
                try { _session.Shelf.Add(shelved); ShowChatNote(chat, "Added to the GIF shelf"); }
                catch (Exception ex) when (ex is ArgumentException or IOException) { ShowChatNote(chat, ex.Message); }
            });
        if (!chat.Banned && _session.CanEdit(chat, line)) AddAction("Edit", () => StartEdit(line));
        if (!chat.Banned) AddPinActions(chat, line);
        if (line.Text.Length > 0) AddAction("Copy text", async () => await CopyAsync(line.Text, "Copied"));
        if (!chat.Banned && _session.CanDelete(chat, line))
            AddAction("Delete for everyone", () => Ask("Delete this message for everyone in the room? This is best effort: someone who was offline, or whose app keeps what it saw, may still have it.", "Delete", () =>
            {
                _session?.DeleteMessage(chat, line);
                return Task.CompletedTask;
            }), danger: true);
        if (_session.CanDeleteNote(chat, line))
            AddAction("Delete note", () => Ask("Delete this note? It is deleted on all your devices.", "Delete", () =>
            {
                _session?.DeleteNote(chat, line);
                return Task.CompletedTask;
            }), danger: true);
        if (!line.Mine && line.Source is { } source)
        {
            var who = _session.SenderOf(chat, source);
            if (chat.IsRoom && _session.CanBan(chat, who))
                AddAction("Ban sender", () => Ask($"Ban {who.Name} from this room? Everyone's Yaparr stops showing their messages and voice.", "Ban", () =>
                {
                    try { _session.Ban(chat, who); ShowChatNote(chat, who.Name + " is banned"); }
                    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { ShowChatNote(chat, ex.Message); }
                    return Task.CompletedTask;
                }), danger: true);
            if (_session.CanReport(chat, line)) AddAction("Report to admins…", () => _ = ReportMessageAsync(chat, source), danger: true);
            AddAction("Block sender", () => AskBlock(who.Id, who.Name), danger: true);
        }
        ActionPanel.IsVisible = true;
    }

    // To the room's owner and admins, as a direct message: there is nobody else to tell.
    private async Task ReportMessageAsync(Chat chat, Yaparr.Chat.ChatMessage message)
    {
        var reason = await AskTextAsync($"Report this message from {message.From.DisplayName} to the people who run this room. It is sent to them as a direct message. Why? (optional)",
            maxLength: Yaparr.AppCore.RoomReport.MaxReason, ok: "Send report", mayBeEmpty: true);
        if (reason == null || _session == null) return;
        ShowChatNote(chat, await _session.SendRoomReportAsync(chat, message, reason));
    }

    private void AddAction(string label, Action action, bool danger = false)
    {
        var item = new Avalonia.Controls.Button
        {
            Content = label,
            FontSize = 16,
            MinHeight = 56,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Padding = new Avalonia.Thickness(16, 0),
            Background = Avalonia.Media.Brushes.Transparent,
            Foreground = Yaparr.AndroidApp.Theme.Brush(danger ? "Bad" : "Ink"),
        };
        item.Click += (_, _) => { ActionPanel.IsVisible = false; action(); };
        ActionList.Children.Add(item);
    }

    // Going back is automatic: when the person scrolls up to the top of the messages the next page of older ones is read (from this phone's history or, when it has no
    // more, from the others), with a spinner as the first row of the list meanwhile and "End Of Messages" when there is nothing more. A chat whose messages fit on the
    // screen has no scrolling to do, so its top counts as reached shortly after it opens.
    private const double TopReachedWithin = 48;
    private ScrollViewer? _messagesScroll;

    private void MessagesTemplateApplied(object? sender, Avalonia.Controls.Primitives.TemplateAppliedEventArgs e)
    {
        if (_messagesScroll != null) _messagesScroll.ScrollChanged -= MessagesScrolled;
        _messagesScroll = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
        if (_messagesScroll != null) _messagesScroll.ScrollChanged += MessagesScrolled;
    }

    private void MessagesScrolled(object? sender, ScrollChangedEventArgs e)
    {
        // Scrolled up to the top (not a list that was only laid out).
        if (_current is { } chat && _session != null && e.OffsetDelta.Y < 0 && _messagesScroll is { } scroll && scroll.Offset.Y <= TopReachedWithin)
            _session.LoadEarlier(chat);
        UpdateJumpButton();
    }

    private void CheckTopReached(Chat chat)
    {
        if (_current == chat && _session != null && _messagesScroll is { } scroll && scroll.Extent.Height <= scroll.Viewport.Height + 1)
            _session.LoadEarlier(chat);
    }

    // Older messages were put above the ones on show: the one that was at the top stays where it was, so the list does not jump.
    private void KeepPlaceAfterEarlier(Chat chat, Line anchor) => Dispatcher.UIThread.Post(() =>
    {
        if (_current == chat && chat.Shown.Contains(anchor)) Messages.ScrollIntoView(anchor);
    });

    // A tap on the quote in a reply goes to the message it answers, in its channel.
    private async void QuoteTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: Line { ReplyKey: { } key } } || _current is not { } chat) return;
        e.Handled = true;
        await GoToMessageAsync(chat, key);
    }

    // Shows the message with this key in the open chat: in its channel, scrolled into view. A message this phone no longer has is asked for from the others.
    private async Task GoToMessageAsync(Chat chat, string key)
    {
        if (_session == null) return;
        var original = chat.FindByKey(key);
        if (original == null)
        {
            // Not on the screen: it is brought from what this phone holds, or asked for from the others, and arrives like any message.
            if (_session.RequestOriginal(chat, key) == 0) { chat.Status = "Nobody is connected who could have that message"; return; }
            chat.Status = "Looking for that message…";
            for (int waited = 0; original == null && waited < 6000; waited += 200)
            {
                await Task.Delay(200);
                original = chat.FindByKey(key);
            }
            chat.Status = original == null ? "That message is no longer held by anyone connected" : "";
            if (original == null || _current != chat) return;
        }
        if (original.Channel is { } channel && channel != chat.CurrentChannel) _session.SelectChannel(chat, channel);
        // After the list has been laid out, which a chat only just opened has not been yet.
        var target = original;
        Dispatcher.UIThread.Post(() => { if (_current == chat && chat.Shown.Contains(target)) Messages.ScrollIntoView(target); }, DispatcherPriority.Background);
        // A message that has only just been put into the list (one older than what was read) has no size yet, so the first scroll lands short of it: again once it has been laid out.
        await Task.Delay(150);
        if (_current == chat && chat.Shown.Contains(target)) Messages.ScrollIntoView(target);
    }

    // While an @ and some letters end the text, the people they could mean are offered.
    private void InputChanged(object? sender, TextChangedEventArgs e)
    {
        UpdateEmojiBar();
        if (!string.IsNullOrEmpty(InputBox.Text)) { _current?.Room?.SendTyping(); _current?.Direct?.SendTyping(); }
        if (_current is not { IsRoom: true } chat || _session == null) { MentionBar.IsVisible = false; return; }
        var text = InputBox.Text ?? "";
        int caret = Math.Min(InputBox.CaretIndex, text.Length);
        int start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        if (start >= caret || text[start] != '@') { MentionBar.IsVisible = false; return; }
        var prefix = text[(start + 1)..caret];
        var people = _session.Mentionable(chat).Where(p => p.Name.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase)).Take(12).ToList();
        // Everyone at once, offered first to those who may call everyone: from anyone else the members' apps would not take it.
        if (chat.Room is { MyRole: >= RoomRole.Admin } && Mention.EveryoneName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            people.Insert(0, new Person(Mention.EveryoneName, Mention.Everyone.Account.Value));
        MentionList.ItemsSource = people;
        MentionBar.IsVisible = people.Count > 0;
    }

    private void MentionChosen(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: Person person }) return;
        var text = InputBox.Text ?? "";
        int caret = Math.Min(InputBox.CaretIndex, text.Length);
        int start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        if (start >= caret || text[start] != '@') return;
        var tag = "@" + person.Name + " ";
        InputBox.Text = text[..start] + tag + text[caret..];
        InputBox.CaretIndex = start + tag.Length;
        _named[person.Id] = person.Name;
        MentionBar.IsVisible = false;
    }

    // The people whose @name is still in the text, as the library wants them.
    private List<Mention> NamedPeople(string text) =>
        _named.Where(kv => text.Contains("@" + kv.Value, StringComparison.Ordinal))
            .Select(kv => new Mention(new Yaparr.Identity.PeerId(kv.Key), kv.Value)).ToList();

    // Pick pictures (one or several) with the system's chooser and send them, with what is typed as the caption of the first (the + button's "Image", see AttachClicked).
    private async Task SendPictureFromChooserAsync()
    {
        if (_current == null || _session == null || MainActivity.Instance is not { } activity) return;
        var chat = _current;
        var picked = await activity.PickPicturesAsync();
        await SendPicturesAsync(chat, picked);
    }

    // Take a photo with the phone's camera app and send it (the + button's "Take a photo").
    private async Task SendPhotoFromCameraAsync()
    {
        if (_current == null || _session == null || MainActivity.Instance is not { } activity) return;
        var chat = _current;
        var photo = await activity.TakePhotoAsync();
        if (photo is not { } file) return;
        await SendPicturesAsync(chat, new List<(byte[] Bytes, string Name)> { file });
    }

    // Each picture goes as its own message, in the order chosen. The caption and the reply belong to the first one. One that fails is skipped and counted, so the rest still go.
    private async Task SendPicturesAsync(Chat chat, List<(byte[] Bytes, string Name)> pictures)
    {
        if (_session == null || pictures.Count == 0) return;
        var caption = (InputBox.Text ?? "").Trim();
        var reply = _replyTo;
        int sent = 0;
        string? lastProblem = null;
        for (int i = 0; i < pictures.Count; i++)
        {
            if (pictures.Count > 1) ShowChatNote(chat, $"Sending picture {i + 1} of {pictures.Count}…");
            try
            {
                await _session.SendPictureAsync(chat, pictures[i].Bytes, pictures[i].Name, i == 0 ? caption : "", i == 0 ? reply?.Id : null);
                sent++;
                if (i == 0) { InputBox.Text = ""; ClearReply(); }
                ScrollToEnd();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                lastProblem = ex.Message;
                if (pictures.Count == 1) { ShowChatNote(chat, ex.Message); return; }
            }
        }
        if (pictures.Count > 1)
            ShowChatNote(chat, sent == pictures.Count ? $"Sent {sent} pictures." : $"Sent {sent} of {pictures.Count} pictures. {lastProblem}");
    }

    // ---- the GIF shelf ----
    // "Mine" is a folder on this phone (see GifShelf); "This room" is the room's shared shelf, fetched when the tab is opened (see ChatRoom.Gifs).

    private int _shelfVersion;
    private bool _shelfShowsRoom;
    private readonly Dictionary<string, byte[]?> _roomPreviews = new();

    private async void ShelfClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || _current == null) return;
        _shelfShowsRoom = false;
        ShelfPanel.IsVisible = true;
        await ShowShelfTabAsync();
    }

    private async void ShelfMineClicked(object? sender, RoutedEventArgs e) { _shelfShowsRoom = false; await ShowShelfTabAsync(); }

    private async void ShelfRoomClicked(object? sender, RoutedEventArgs e) { _shelfShowsRoom = true; await ShowShelfTabAsync(); }

    private void ShelfCloseClicked(object? sender, RoutedEventArgs e) => ShelfPanel.IsVisible = false;

    private async Task ShowShelfTabAsync()
    {
        bool hasRoom = _current?.Room != null;
        ShelfRoomTab.IsVisible = ShelfMineTab.IsVisible = hasRoom;
        if (!hasRoom) _shelfShowsRoom = false;
        ShelfMineTab.Classes.Set("primary", !_shelfShowsRoom);
        ShelfRoomTab.Classes.Set("primary", _shelfShowsRoom);
        ShelfAddButton.Content = _shelfShowsRoom ? "Add to the room" : "Add a picture";
        if (_shelfShowsRoom) _current?.Room?.RequestGifs();
        await FillShelfAsync();
    }

    private static string CountText(int n) => n == 1 ? "1 picture" : n + " pictures";

    private async Task FillShelfAsync()
    {
        if (_session == null) return;
        int version = ++_shelfVersion;
        if (_shelfShowsRoom && _current is { Room: { } room } roomChat)
        {
            var gifs = await Task.Run(() => room.Gifs);
            if (version != _shelfVersion) return;
            ShelfGrid.Children.Clear();
            ShelfHint.Text = gifs.Count == 0
                ? $"Nothing here yet. Add a GIF or picture and everyone in this room can send it."
                : CountText(gifs.Count) + ". Tap one to send it, hold it for more.";
            foreach (var chunk in gifs.Chunk(18))
            {
                var loaded = await Task.Run(() => chunk.Select(gif =>
                {
                    byte[]? preview = null;
                    if (gif.Available)
                    {
                        lock (_roomPreviews)
                            if (!_roomPreviews.TryGetValue(gif.Hash, out preview))
                            {
                                preview = room.GetGif(gif.Id) is { } file ? GifShelf.PreviewOf(file) : null;
                                _roomPreviews[gif.Hash] = preview;
                            }
                    }
                    return (gif, bitmap: preview == null ? null : new Avalonia.Media.Imaging.Bitmap(new MemoryStream(preview)));
                }).ToList());
                if (version != _shelfVersion) { foreach (var (_, bitmap) in loaded) bitmap?.Dispose(); return; }
                foreach (var (gif, bitmap) in loaded) ShelfGrid.Children.Add(RoomShelfTile(roomChat, room, gif, bitmap));
            }
            return;
        }

        var shelf = _session.Shelf;
        var items = await Task.Run(() => shelf.List());
        if (version != _shelfVersion) return;
        ShelfGrid.Children.Clear();
        ShelfHint.Text = items.Count == 0
            ? "Nothing here yet. Hold a picture in a chat and choose Add to my GIF shelf."
            : CountText(items.Count) + ". Tap one to send it, hold it for more.";
        // A few previews at a time, so a long shelf opens at once and fills in.
        foreach (var chunk in items.Chunk(18))
        {
            var loaded = await Task.Run(() => chunk.Select(item =>
            {
                var preview = shelf.Preview(item.Id);
                return (item, bitmap: preview == null ? null : new Avalonia.Media.Imaging.Bitmap(new MemoryStream(preview)));
            }).ToList());
            if (version != _shelfVersion) { foreach (var (_, bitmap) in loaded) bitmap?.Dispose(); return; }
            foreach (var (item, bitmap) in loaded) ShelfGrid.Children.Add(MyShelfTile(item, bitmap));
        }
    }

    // A tile for a picture. A GIF plays while its tile is on screen: the file is read when the tile scrolls into view and let go when it scrolls
    // out, so a long shelf keeps only what is visible in memory. Tap sends; hold opens a small menu.
    private Control ShelfTile(bool isGif, Avalonia.Media.Imaging.Bitmap? bitmap, Func<byte[]?> read, Func<Task>? send, string title, Action<List<(string, Action, bool)>> menu)
    {
        var image = new AnimatedImage { Source = bitmap, Stretch = Avalonia.Media.Stretch.Uniform, MaxFrameSide = 240 };
        var tile = new Avalonia.Controls.Button
        {
            Width = 92, Height = 92, Padding = new Avalonia.Thickness(0), Margin = new Avalonia.Thickness(3), Background = Avalonia.Media.Brushes.Transparent,
            ClipToBounds = true, CornerRadius = new Avalonia.CornerRadius(8),
            Content = bitmap != null ? image : new TextBlock { Text = "\u2026", Opacity = 0.5, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
        };
        if (isGif && bitmap != null)
        {
            bool playing = false;
            tile.EffectiveViewportChanged += async (_, args) =>
            {
                bool inView = args.EffectiveViewport.Width > 0 && args.EffectiveViewport.Height > 0;
                if (inView == playing) return;
                playing = inView;
                if (!inView) { image.Animation = null; image.Source = bitmap; return; }
                var data = await Task.Run(read);
                if (playing) image.Animation = data;
            };
        }
        bool held = false;
        tile.Holding += (_, args) =>
        {
            if (args.HoldingState != HoldingState.Started) return;
            held = true;
            args.Handled = true;
            var actions = new List<(string, Action, bool)>();
            menu(actions);
            ActionTitle.Text = title;
            ActionList.Children.Clear();
            foreach (var (label, action, danger) in actions) AddAction(label, action, danger);
            ActionPanel.IsVisible = true;
        };
        tile.Click += async (_, _) =>
        {
            if (held) { held = false; return; }
            if (send != null) await send();
        };

        return tile;
    }

    private Control MyShelfTile(ShelfItem item, Avalonia.Media.Imaging.Bitmap? bitmap) =>
        ShelfTile(item.IsGif, bitmap, () => _session?.Shelf.Read(item.Id), () => SendFromShelfAsync(item), item.IsGif ? "GIF" : "Picture", actions =>
        {
            if (_current?.Room is { } room)
                actions.Add(("Share with this room", async () =>
                {
                    try
                    {
                        var data = await Task.Run(() => _session?.Shelf.Read(item.Id));
                        if (data != null) await Task.Run(() => room.AddGif(data));
                        if (_current != null) ShowChatNote(_current, "Added to the room's GIF shelf");
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { if (_current != null) ShowChatNote(_current, ex.Message); }
                }, false));
            actions.Add(("Remove from my shelf", () => Ask("Take this picture off your GIF shelf? It is only removed from this phone.", "Remove", async () =>
            {
                _session?.Shelf.Remove(item.Id);
                await FillShelfAsync();
            }), true));
        });

    private Control RoomShelfTile(Chat chat, Yaparr.Chat.ChatRoom room, GifInfo gif, Avalonia.Media.Imaging.Bitmap? bitmap) =>
        ShelfTile(gif.IsGif, bitmap, () => room.GetGif(gif.Id), gif.Available ? () => SendFromRoomAsync(chat, room, gif) : null, "Added by " + gif.OwnerName, actions =>
        {
            if (gif.Available)
                actions.Add(("Add to my shelf", () =>
                {
                    try { if (room.GetGif(gif.Id) is { } data) { _session?.Shelf.Add(data); ShowChatNote(chat, "Added to your GIF shelf"); } }
                    catch (Exception ex) when (ex is ArgumentException or IOException) { ShowChatNote(chat, ex.Message); }
                }, false));
            if (_session != null && _session.CanRemoveGif(chat, gif))
                actions.Add((_session.IsMine(gif) ? "Remove from the room's shelf" : "Take down for everyone", () => Ask(
                    _session.IsMine(gif) ? "Remove this picture from the room's GIF shelf for everyone?" : $"Take this picture, added by {gif.OwnerName}, off the room's GIF shelf for everyone?",
                    "Remove", async () =>
                    {
                        try { _session?.RemoveGif(chat, gif); }
                        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { ShowChatNote(chat, ex.Message); }
                        await FillShelfAsync();
                    }), true));
        });

    private async Task SendFromShelfAsync(ShelfItem item)
    {
        if (_current == null || _session == null) return;
        var chat = _current;
        ShelfPanel.IsVisible = false;
        var data = await Task.Run(() => _session.Shelf.Read(item.Id));
        if (data == null) { ShowChatNote(chat, "That picture is no longer on the shelf"); return; }
        _session.Shelf.Used(item.Id);
        await SendShelfPictureAsync(chat, data, item.Id);
    }

    private async Task SendFromRoomAsync(Chat chat, Yaparr.Chat.ChatRoom room, GifInfo gif)
    {
        ShelfPanel.IsVisible = false;
        var data = await Task.Run(() => room.GetGif(gif.Id));
        if (data == null) { ShowChatNote(chat, "That picture is no longer on the room's shelf"); return; }
        var extension = gif.Mime switch { "image/gif" => ".gif", "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" };
        await SendShelfPictureAsync(chat, data, gif.Hash[..16] + extension);
    }

    private async Task SendShelfPictureAsync(Chat chat, byte[] data, string name)
    {
        if (_session == null) return;
        var caption = (InputBox.Text ?? "").Trim();
        try
        {
            var reply = _replyTo;
            await _session.SendPictureAsync(chat, data, name, caption, reply?.Id);
            InputBox.Text = "";
            ClearReply();
            ScrollToEnd();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ShowChatNote(chat, ex.Message);
        }
    }

    private async void ShelfAddClicked(object? sender, RoutedEventArgs e)
    {
        if (_session == null || MainActivity.Instance is not { } activity) return;
        var picked = await activity.PickPictureAsync();
        if (picked is not { } file) return;
        try
        {
            if (_shelfShowsRoom && _current?.Room is { } room) await Task.Run(() => room.AddGif(file.Bytes));
            else await Task.Run(() => _session.Shelf.Add(file.Bytes));
            await FillShelfAsync();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            ShelfHint.Text = ex.Message;
        }
    }

    // A line under the title for a few seconds, then who is here again.
    private async void ShowChatNote(Chat chat, string text)
    {
        chat.Status = text;
        await Task.Delay(5000);
        if (chat.Status == text) _session?.RefreshStatus(chat);
    }

    // A tap on a picture: big if it is here, otherwise fetch it.
    private void PictureTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: Line line } || _session == null) return;
        if (!line.HasPicture) { _session.DownloadPicture(line); return; }
        ShowBigPicture(line);
    }

    private void PictureCloseClicked(object? sender, RoutedEventArgs e)
    {
        PicturePanel.IsVisible = false;
        BigPicture.Animation = null;
        _fingers.Clear();
    }

    // Save: the system asks where, so the app needs no permission for the phone's storage.
    private async void PictureSaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_bigLine is not { Attachment: { } a } line || _session == null || MainActivity.Instance is not { } activity) return;
        var bytes = _session.PictureBytes(line);
        if (bytes == null) return;
        bool saved = await activity.SaveFileAsync(bytes, a.FileName, a.Mime);
        if (saved && _current != null) ShowChatNote(_current, "Picture saved");
    }

    // Each press moves this chat's (or channel's) timer on: off, 1 hour, 1 day, 1 week.
    private void TimerClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is not { } chat) return;
        var timer = chat.CycleDisappear();
        chat.Status = timer is { } t ? $"New messages here disappear after {Disappearing.Name(t)}. A changed app or a screenshot can still keep them." : "New messages here no longer disappear.";
    }

    private async void SendClicked(object? sender, RoutedEventArgs e) => await SendAsync();

    private async void InputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SendAsync();
    }

    private async Task SendAsync()
    {
        var text = (InputBox.Text ?? "").Trim();
        if (text.Length == 0 || _current is not { } chat || _session == null) return;
        if (_editing is { } editing)
        {
            try
            {
                if (text != editing.Text) await _session.EditAsync(chat, editing, text);
                ClearReply();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException) { chat.Status = "Could not change it: " + ex.Message; }
            return;
        }
        var reply = _replyTo;
        var mentions = NamedPeople(text);
        InputBox.Text = "";
        ClearReply();
        try { await _session.SendAsync(chat, text, reply?.Id, mentions); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            chat.Status = "Could not send: " + ex.Message;
            InputBox.Text = text;
            if (reply != null) StartReply(reply);
        }
    }

    private async Task CopyAsync(string text, string done)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard || _current == null) return;
        await clipboard.SetTextAsync(text);
        _current.Status = done;
    }

    private async void CopyInviteClicked(object? sender, RoutedEventArgs e)
    {
        if (_current?.Invite is { } invite) await CopyAsync(invite, "Invite copied. Share it only with people you want in the room.");
    }

    private async void CopyInviteLinkClicked(object? sender, RoutedEventArgs e)
    {
        if (_current?.Invite is { } invite) await CopyAsync(DeepLink.RoomLink(invite), "Invite link copied. Anyone who has it can join the room, so share it carefully.");
    }

    private async void CopyChatLinkClicked(object? sender, RoutedEventArgs e)
    {
        if (_current?.Direct is { } direct) await CopyAsync(DeepLink.ChatLink(direct.PeerId.Value), "A link to add them as a friend was copied.");
    }

    private async void CopyIdClicked(object? sender, RoutedEventArgs e)
    {
        if (_current?.Direct is { } direct) await CopyAsync(direct.PeerId.Value, "Their ID was copied.");
    }

    // ---- the people of a room ----

    private void PeopleClicked(object? sender, RoutedEventArgs e)
    {
        if (_current == null || _session == null) return;
        PeopleList.ItemsSource = _session.PeopleOf(_current);
        PeoplePanel.IsVisible = true;
    }

    // A tap on a name beside a message: the person's profile card.
    private void SenderTapped(object? sender, TappedEventArgs e)
    {
        if (_session == null || sender is not Control { DataContext: Line { Account: { Length: 64 } account } line }) return;
        e.Handled = true;
        if (_session.CardFor(account, line.Who) is { } card) ShowProfileCard(card);
    }

    private void ShowProfileCard(ProfileCard card)
    {
        var body = ProfileCardBody.Children;
        body.Clear();
        var head = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12 };
        var picture = AvatarBrushes.For(card.Account);
        var initial = new TextBlock { Foreground = Avalonia.Media.Brushes.White, FontWeight = Avalonia.Media.FontWeight.SemiBold, FontSize = 20, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        if (picture == null && card.Name.Length > 0) initial.Text = new System.Globalization.StringInfo(card.Name).SubstringByTextElements(0, 1).ToUpperInvariant();
        head.Children.Add(new Border { Width = 48, Height = 48, CornerRadius = new Avalonia.CornerRadius(24), Background = picture ?? Yaparr.AndroidApp.Theme.TintFor(card.Name), Child = initial });
        head.Children.Add(new TextBlock { Text = card.IsMe ? card.Name + " (you)" : card.Name, FontSize = 16, FontWeight = Avalonia.Media.FontWeight.Bold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 250, Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
        body.Add(head);
        if (card.HasStatus) body.Add(new TextBlock { Text = card.Status, FontSize = 14, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
        if (card.HasBio) body.Add(new TextBlock { Text = card.Bio, FontSize = 14, FontStyle = Avalonia.Media.FontStyle.Italic, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
        foreach (var link in card.Links)
        {
            var url = link;
            var tap = new TextBlock { Text = url, FontSize = 14, Padding = new Avalonia.Thickness(0, 6), Background = Avalonia.Media.Brushes.Transparent, TextDecorations = Avalonia.Media.TextDecorations.Underline, Foreground = Yaparr.AndroidApp.Theme.Brush("Accent"), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            tap.Tapped += (_, _) => { ProfileCardPanel.IsVisible = false; OpenLink(url); };
            body.Add(tap);
        }
        if (card.IsEmpty) body.Add(new TextBlock { Text = card.EmptyText, FontSize = 14, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
        if (!card.IsMe && _session?.Node?.IsBlocked(new PeerId(card.Account)) == false)
        {
            var chat = new Avalonia.Controls.Button { Content = "Send a direct message", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
            chat.Click += async (_, _) =>
            {
                ProfileCardPanel.IsVisible = false;
                if (_session != null) OpenChat(await _session.OpenDirectAsync(new PeerId(card.Account)));
            };
            body.Add(chat);
        }
        var close = new Avalonia.Controls.Button { Content = "Close", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        close.Click += (_, _) => ProfileCardPanel.IsVisible = false;
        body.Add(close);
        ProfileCardPanel.IsVisible = true;
    }

    private void PeopleCloseClicked(object? sender, RoutedEventArgs e) => PeoplePanel.IsVisible = false;

    // A tap on a person in the list: write to them, and what an owner or admin can do about them.
    private void PersonSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (PeopleList.SelectedItem is not Person person || _session == null || _current is not { } chat) return;
        PeopleList.SelectedItem = null;
        PeoplePanel.IsVisible = false;
        ActionTitle.Text = person.Role.Length > 0 ? person.Name + " (" + person.Role.ToLowerInvariant() + ")" : person.Name;
        ActionList.Children.Clear();
        var id = new PeerId(person.Id);
        if (_session.Node is { } node) AddSecurity(node.GetPersonSecurity(id));
        AddAction("Message", () => _ = OpenPersonAsync(person));
        AddCompare(id, person.Name);
        if (person.Id != _session.Node?.AccountId.Value && _session.Node?.IsBlocked(new PeerId(person.Id)) == false)
            AddAction("Invite to another room", () => ChooseRoomToInvite(except: chat, async room =>
            {
                var direct = await _session.OpenDirectAsync(new PeerId(person.Id));
                await InviteAsync(direct, person.Name, room, noteIn: chat);
            }));
        if (_session.CanSetAdmin(chat, person))
        {
            bool admin = _session.IsAdmin(person);
            AddAction(admin ? "Remove as admin" : "Make admin", () =>
            {
                try { _session.SetAdmin(chat, person, !admin); ShowChatNote(chat, admin ? person.Name + " is no longer an admin" : person.Name + " is now an admin"); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { ShowChatNote(chat, ex.Message); }
            });
        }
        if (_session.CanBan(chat, person))
            AddAction("Ban from this room", () => Ask($"Ban {person.Name} from this room? Everyone's Yaparr stops showing their messages and voice. They still hold the invite, so they can come back under a new identity. You can unban them from Blocked and banned.", "Ban", () =>
            {
                try { _session.Ban(chat, person); ShowChatNote(chat, person.Name + " is banned"); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { ShowChatNote(chat, ex.Message); }
                return Task.CompletedTask;
            }), danger: true);
        if (_session.CanRemove(chat, person))
            AddAction("Remove from this room", () => Ask($"Remove {person.Name} from this room? They disappear from everyone's list of people, and their Yaparr leaves the room if they are on now. This is not a ban: nothing keeps them out, and they are back as soon as they open the invite again. To keep someone out, ban them.", "Remove", () =>
            {
                try { _session.RemoveFromRoom(chat, person); ShowChatNote(chat, person.Name + " was removed from the room"); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { ShowChatNote(chat, ex.Message); }
                return Task.CompletedTask;
            }), danger: true);
        AddAction("Block", () => AskBlock(person.Id, person.Name), danger: true);
        ActionPanel.IsVisible = true;
    }

    private async Task OpenPersonAsync(Person person)
    {
        if (_session == null) return;
        var from = _current;
        if (from != null) from.Status = $"Looking for {person.Name}. This can take a minute if they just came online...";
        try
        {
            var chat = await _session.OpenDirectAsync(new PeerId(person.Id));
            OpenChat(chat);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or TimeoutException)
        {
            if (from != null) from.Status = "Could not reach them: " + ex.Message;
        }
        finally { if (from != null && from != _current) _session.RefreshStatus(from); }
    }

    // ---- a line of text to answer, and renaming a room ----

    private Action<string>? _prompted;
    private Action? _promptDeclined, _promptAlternative;
    private bool _promptMayBeEmpty;

    private void AskText(string title, string initial, Action<string> done, Action? declined = null, string? alternative = null, Action? chosen = null, int maxLength = 40,
        string ok = "Save", bool mayBeEmpty = false)
    {
        PromptOkButton.Content = ok;
        _promptMayBeEmpty = mayBeEmpty;
        PromptTitle.Text = title;
        PromptBox.MaxLength = maxLength;
        PromptBox.Text = initial;
        _prompted = done;
        _promptDeclined = declined;
        _promptAlternative = chosen;
        PromptAltButton.Content = alternative;
        PromptAltButton.IsVisible = alternative != null;
        PromptPanel.IsVisible = true;
        PromptBox.Focus();
        PromptBox.SelectAll();
    }

    private void PromptOkClicked(object? sender, RoutedEventArgs e)
    {
        PromptPanel.IsVisible = false;
        var done = _prompted;
        var declined = _promptDeclined;
        _prompted = null;
        _promptDeclined = _promptAlternative = null;
        var text = (PromptBox.Text ?? "").Trim();
        if (text.Length > 0 || _promptMayBeEmpty) done?.Invoke(text);
        else declined?.Invoke();
    }

    private void PromptAltClicked(object? sender, RoutedEventArgs e)
    {
        PromptPanel.IsVisible = false;
        var chosen = _promptAlternative;
        _prompted = null;
        _promptDeclined = _promptAlternative = null;
        chosen?.Invoke();
    }

    private void PromptCancelClicked(object? sender, RoutedEventArgs e)
    {
        PromptPanel.IsVisible = false;
        var declined = _promptDeclined;
        _prompted = null;
        _promptDeclined = _promptAlternative = null;
        declined?.Invoke();
    }

    // A new name for the room, for you only; the others keep the name they gave it.
    private void RenameClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is not { IsRoom: true } chat || _session == null) return;
        AskText("A new name for this room (only you see it):", chat.Title, label => _session?.RenameRoom(chat, label));
    }

    // ---- blocking ----

    private void AskBlock(string accountId, string name) =>
        Ask($"Block {name}? You will no longer see their messages or hear them, they disappear from your lists, and your connection to them is closed. They are not told, and everyone else still sees them. You can unblock them from Blocked and banned.", "Block", () =>
        {
            try
            {
                _session?.Block(accountId, name);
                if (_current != null) ShowChatNote(_current, name + " is blocked");
            }
            catch (ArgumentException ex) { if (_current != null) ShowChatNote(_current, ex.Message); }
            return Task.CompletedTask;
        });

    private void BlockDirectClicked(object? sender, RoutedEventArgs e)
    {
        if (_current?.Direct is { } direct) AskBlock(direct.PeerId.Value, _current.Title);
    }

    // Who is blocked (by you) and who is banned from this room, each with a button to lift it.
    private void BlockedClicked(object? sender, RoutedEventArgs e) => ShowBlocked();

    private void ShowBlocked()
    {
        if (_session == null) return;
        BlockedList.Children.Clear();
        void Header(string text) => BlockedList.Children.Add(new TextBlock { Text = text, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Avalonia.Thickness(4, 10, 4, 4), Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
        void Row(Person person, string button, Action lift)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            grid.Children.Add(new TextBlock { Text = person.Name, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Avalonia.Thickness(4, 0), Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
            var lifter = new Avalonia.Controls.Button { Content = button, Padding = new Avalonia.Thickness(14, 8) };
            Grid.SetColumn(lifter, 1);
            lifter.Click += (_, _) => { lift(); ShowBlocked(); };
            grid.Children.Add(lifter);
            BlockedList.Children.Add(grid);
        }
        Header("Blocked by you");
        var blocked = _session.BlockedPeople();
        if (blocked.Count == 0) BlockedList.Children.Add(new TextBlock { Text = "No one.", Margin = new Avalonia.Thickness(4), Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
        foreach (var person in blocked) Row(person, "Unblock", () => _session.Unblock(person.Id));
        if (_current is { IsRoom: true } chat)
        {
            Header("Banned from this room");
            var banned = _session.BannedPeople(chat);
            if (banned.Count == 0) BlockedList.Children.Add(new TextBlock { Text = "No one.", Margin = new Avalonia.Thickness(4), Foreground = Yaparr.AndroidApp.Theme.Brush("Muted") });
            foreach (var person in banned)
            {
                if (chat.Room is { MyRole: >= RoomRole.Admin }) Row(person, "Unban", () => { try { _session.Unban(chat, person.Id); } catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { ShowChatNote(chat, ex.Message); } });
                else BlockedList.Children.Add(new TextBlock { Text = person.Name, Margin = new Avalonia.Thickness(4, 4), Foreground = Yaparr.AndroidApp.Theme.Brush("Ink") });
            }
        }
        BlockedPanel.IsVisible = true;
    }

    private void BlockedCloseClicked(object? sender, RoutedEventArgs e) => BlockedPanel.IsVisible = false;

    // ---- deleting a direct chat ----

    private void DeleteChatClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is not { IsRoom: false, IsNotes: false, Direct: not null } chat) return;
        Ask($"Delete your chat with {chat.Title} and all its messages? It goes from your other devices too, and it cannot be undone. {chat.Title} keeps their copy; if they send you a message, the chat starts again with only what is new.",
            "Delete chat", () =>
            {
                if (_session?.DeleteDirect(chat) == true) BackToList();
                return Task.CompletedTask;
            });
    }

    // ---- leaving a room ----

    private void LeaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is not { IsRoom: true } chat) return;
        Ask($"Leave \"{chat.Title}\"? You leave it on your other devices too. You can join again with an invite.", "Leave the room", async () =>
        {
            if (_session != null) await _session.LeaveAsync(chat);
            BackToList();
        });
    }

    private Action? _declined;

    private async void TrustKeyClicked(object? sender, RoutedEventArgs e)
    {
        if (_current is not { ChangedKey: { } who } chat || _session?.Node is not { } node) return;
        if (!await ConfirmAsync(ChangedKeyNotice.Question(who), ChangedKeyNotice.Button)) return;
        node.TrustNewPostQuantumKey(who.Account);
        chat.UpdateKeyNote(node);
    }

    private void Ask(string text, string yes, Func<Task> action, Action? declined = null)
    {
        ConfirmText.Text = text;
        ConfirmYes.Content = yes;
        _confirmed = action;
        _declined = declined;
        ConfirmPanel.IsVisible = true;
    }

    private async void ConfirmYesClicked(object? sender, RoutedEventArgs e)
    {
        ConfirmPanel.IsVisible = false;
        var action = _confirmed;
        _confirmed = null;
        _declined = null;
        if (action != null) await action();
        _ = HandleLinksAsync();
    }

    private void ConfirmNoClicked(object? sender, RoutedEventArgs e)
    {
        ConfirmPanel.IsVisible = false;
        var declined = _declined;
        _confirmed = null;
        _declined = null;
        declined?.Invoke();
        _ = HandleLinksAsync();
    }
}
