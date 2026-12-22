using System.Collections.ObjectModel;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AndroidApp;

/// <summary>A person of a room, for the list of people.</summary>
public sealed record Person(string Name, string Id, string Role = "", string Status = "", string Custom = "", string Bio = "", string Links = "")
{
    /// <summary>Their custom status as one line ("🌴 On holiday · Do Not Disturb"), their bio and their links, when they have shared them.</summary>
    public bool HasCustom => Custom.Length > 0;
    public bool HasBio => Bio.Length > 0;
    public bool HasLinks => Links.Length > 0;

    /// <summary>Whether this person has said they use Yaparr Cloud (a small cloud shows next to their name).</summary>
    public bool UsesCloud => Id is { Length: 64 } && Line.CloudCheck?.Invoke(Id) == true;
}

/// <summary>
/// The running app behind the screens: the chat node, and a <see cref="Chat"/> for each room and direct chat. It keeps the rooms
/// you joined in the settings (the same way the desktop app does, so the account sync between your devices finds them), brings
/// them back when the app starts, and counts what is unread. Everything that reaches the screens is passed to the UI thread.
/// </summary>
public sealed partial class Session : IDisposable
{
    private readonly AppData _data;
    private readonly AppSettings _settings;
    private readonly ReadMarks _marks;
    private readonly Dictionary<ChatRoom, Chat> _rooms = new();
    private readonly Dictionary<string, Chat> _directs = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _syncTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _cloudTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly DispatcherTimer _cloudSoon = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _autoBackupTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly DispatcherTimer _mailboxTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly DispatcherTimer _mailboxSoon = new() { Interval = TimeSpan.FromSeconds(4) };
    private int _mailboxBusy;
    private readonly DeviceSearch _deviceSearch = new();
    private string? _banner;
    private double? _bannerProgress;
    private ChatNode? _node;
    private NetworkWatch? _networkWatch;
    private PowerSaveWatch? _powerWatch;
    private bool _metered, _powerSave;

    internal ChatNode? Node => _node;
    private Yaparr.History.Sqlite.SqliteHistoryStore? _historyStore;

    /// <summary>The search of the messages this phone holds; null while the history is not open.</summary>
    public ISearchableHistory? MessageSearch => _historyStore;
    private Chat? _open;
    private RemoteTalk? _talk;   // the talk button held for the call on another of our devices, and the room it is for
    private Chat? _talkChat;
    private ChatRoom? _watching;   // the room whose call on another device of ours we are asking to see who is speaking in
    private bool _channelChoiceDirty;

    public Session(AppData data, AppSettings settings)
    {
        _data = data;
        _settings = settings;
        Chat.BlurSetting = settings.BlurBackground;
        _marks = new ReadMarks(settings.ReadMarks);
        Notifications = new NotificationLog(data.LoadNotifications());
        Notifications.Changed += SaveNotifications;
        SaveNotifications();
        _saveTimer.Tick += (_, _) => Save();
        SetUpLogReports();
    }

    /// <summary>The rooms and direct chats, the one with the newest message first.</summary>
    public ObservableCollection<Chat> Chats { get; } = new();

    /// <summary>A profile picture arrived or changed (the account it belongs to; yours too).</summary>
    public event Action<PeerId>? AvatarChanged;

    private void OnAvatarChanged(PeerId account)
    {
        foreach (var chat in Chats.ToList())
        {
            if (chat.Direct?.PeerId == account) chat.AvatarChanged();
            foreach (var line in chat.AllLines)
                if (line.Account == account.Value) line.AvatarChanged();
        }
        AvatarChanged?.Invoke(account);
    }

    /// <summary>Your own picture, as an image file, or null.</summary>
    public byte[]? MyAvatar => _node?.MyAvatar;

    /// <summary>The account id of this phone, as the pictures are looked up by it.</summary>
    public string? MyAccountId => _node?.AccountId.Value;

    /// <summary>Sets your picture from any picture file (it is cropped to a square and shrunk), or takes it away (null).</summary>
    public void SetAvatar(byte[]? file) => (_node ?? throw new InvalidOperationException("Not connected yet.")).SetAvatar(file == null ? null : ImageTools.Avatar(file));

    /// <summary>Something worth telling the person (a person not found, a room left on another device).</summary>
    public event Action<string>? Notice;

    /// <summary>Who this phone is connected to, as a sentence; said again whenever it changes.</summary>
    public event Action<string>? ConnectionChanged;

    /// <summary>The last sentence <see cref="ConnectionChanged"/> said (empty before the first).</summary>
    public string ConnectionText { get; private set; } = "";

    /// <summary>Whether Yaparr Cloud is acting as the gateway for this phone's UDP traffic (the network blocks UDP), and said again whenever that changes.</summary>
    public Yaparr.Vpn.VpnState GatewayState => _node?.GatewayState ?? Yaparr.Vpn.VpnState.Disconnected;

    public event Action? GatewayChanged;

    /// <summary>The phone joined or left a voice call (what <see cref="VoiceChat"/> says changed).</summary>
    public event Action? CallChanged;

    /// <summary>What the banner above the room list says now (null: hide it), and how far along it is (0 to 1, or null when that cannot be told).</summary>
    public event Action<string?, double?>? SyncChanged;

    /// <summary>This device was just linked to an account: say that it is looking for the device it was linked from.</summary>
    public void BeginDeviceSearch() { _deviceSearch.Begin(); UpdateSync(); }

    private void UpdateSync()
    {
        if (_node is not { } node) return;
        var states = new List<RoomSyncState>();
        foreach (var chat in Chats.ToList())
        {
            if (chat.IsRoom) states.Add(chat.UpdateSync());
            chat.UpdateSecurityNote(node);
            chat.UpdateKeyNote(node);
        }
        var banner = SyncStatus.Banner(_deviceSearch.Update(node), states, out var progress);
        // A lot of history or shelves being taken in from, or kept on, Yaparr Cloud (a new device, a first sync): said, with how far it has come.
        if (_cloudProgress is { } cloud) { banner = cloud.Text; progress = cloud.Fraction; }
        if (banner == _banner && progress == _bannerProgress) return;
        _banner = banner;
        _bannerProgress = progress;
        SyncChanged?.Invoke(banner, progress);
    }

    private (string Text, double Fraction)? _cloudProgress;

    private readonly Queue<string> _log = new();

    /// <summary>Puts a line in the log that goes with a problem report (and nothing else): how many devices this one is connected to, and how many by way of a relay. Used after a push, to see whether the wake-up led to a connection.</summary>
    public void LogConnections(string when)
    {
        if (_node is not { } node) { Log(when + ": not started"); return; }
        var peers = node.ConnectedPeers;
        Log($"{when}: connected to {peers.Count}, {peers.Count(p => p.IsRelayed)} of them relayed");
    }

    private void Log(string line)
    {
        // The file is what goes with a log report, and is still there after a crash.
        _fileLog?.Write(line);
        _reports?.Observe(line, inCall: _call != null);
        lock (_log)
        {
            _log.Enqueue($"{DateTime.Now:HH:mm:ss} {line}");
            while (_log.Count > 300) _log.Dequeue();
        }
    }

    /// <summary>What to send along with a report of a problem: who the phone is, who it is connected to, and what the node has been doing.</summary>
    public string Diagnostics()
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine("Yaparr Android " + (typeof(Session).Assembly.GetName().Version?.ToString() ?? "?"));
        if (_node is { } node)
        {
            text.AppendLine($"account {node.AccountId.Short}, this device {node.Id.Short}");
            text.AppendLine($"rooms {_rooms.Count}, direct chats {_directs.Count}, connected to {node.ConnectedPeers.Count}:");
            foreach (var p in node.ConnectedPeers)
                text.AppendLine($"  {p.DisplayName} {p.Id.Short}{(node.IsMyDevice(p.Id) ? " (your device)" : "")}{(p.IsRelayed ? " (relayed)" : "")} {p.EndPoint}");
        }
        else text.AppendLine("not started");
        text.AppendLine("--- log ---");
        lock (_log) foreach (var line in _log) text.AppendLine(line);
        return text.ToString();
    }

    private void SayConnection()
    {
        if (_node is not { } node) return;
        var peers = node.ConnectedPeers;
        int mine = peers.Count(p => node.IsMyDevice(p.Id));
        string text = peers.Count == 0
            ? "Not connected to anyone yet. Looking for your devices and people..."
            : $"Connected to {peers.Count} device{(peers.Count == 1 ? "" : "s")}" + (mine > 0 ? $", {mine} of them yours" : "");
        ConnectionText = text;
        ConnectionChanged?.Invoke(text);
        // A dot on the picture of a direct chat with someone who is connected now (by any of their devices).
        var online = peers.Select(p => (p.AccountId ?? p.Id).Value).ToHashSet();
        foreach (var chat in _directs.Values) chat.IsOnline = !chat.IsNotes && online.Contains(chat.Direct!.PeerId.Value);
    }

    public bool Started => _node != null;

    public string AccountId => _node?.AccountId.Value ?? "";

    private static void UI(Action action) => Dispatcher.UIThread.Post(action);

    /// <summary>Starts the node and brings back the rooms and direct chats. <paramref name="linked"/> is what a device just linked to an account brings along.</summary>
    public async Task StartAsync(string name, IReadOnlyList<AccountEntry> linked)
    {
        if (_node != null) return;
        var identity = _data.LoadOrCreateIdentity();
        var traversal = TraversalOptions.Load(Path.Combine(_data.Directory, "network.json"));
        var historyCipher = HistoryCipher.LoadOrCreate(Path.Combine(_data.Directory, "history.key"));
        // Asked before the node starts, so a phone on mobile data never says it can relay.
        _metered = NetworkWatch.IsMeteredNow(Android.App.Application.Context);
        _powerWatch = PowerSaveWatch.Start(Android.App.Application.Context, on => UI(() => { _powerSave = on; UpdateRelaying(); }));
        _powerSave = _powerWatch?.IsOn == true;
        var node = _node = new ChatNode(new ChatNodeOptions
        {
            DisplayName = name,
            TypingIndicators = _settings.TypingIndicators,
            RelayForOthers = MayRelayNow(),
            RelayForFriends = MayRelayForFriendsNow(),
            HistoryCipher = historyCipher,
            BlockedPeers = _settings.BlockedPeers.Select(b => new PeerId(b.Id)).ToList(),
            Identity = identity,
            AccountStatePath = _data.AccountStatePath,
            AvatarDirectory = _data.AvatarDirectory,
            AccountEntries = linked,
            HistoryStore = _historyStore = _data.OpenHistoryStore(historyCipher, Log),
            DirectHistoryDirectory = Path.Combine(_data.Directory, "direct"),
            AttachmentDirectory = Path.Combine(_data.Directory, "attachments"),
            FilesDirectory = Path.Combine(_data.Directory, "files"),
            SoundboardDirectory = Path.Combine(_data.Directory, "soundboards"),
            OpenSharedFile = MainActivity.OpenContent,
            SaveReceivedFile = MainActivity.WriteReceivedFile,
            Traversal = traversal,
            Vpn = new VpnController(_data, _settings, () => _node).LoadConfigIfEnabled(),
            UploadTestUrl = ChatNodeOptions.CloudflareUploadTest,
            RolesDirectory = Path.Combine(_data.Directory, "roles"),
            EnableLocalDiscovery = traversal.LocalDiscovery,
            PeerCachePath = Path.Combine(_data.Directory, "peers.json"),
            WakePeersPath = Path.Combine(_data.Directory, "wake-peers.json"),
            WakePeer = address => PushClient.WakeAsync(address),
            ClockOffsetsPath = Path.Combine(_data.Directory, "clocks.json"),
            Dht = new Yaparr.Discovery.Dht.DhtOptions { NodeCachePath = Path.Combine(_data.Directory, "dht-nodes.txt") },
            Log = Log,
        });
        Yaparr.Plugins.BuiltInPlugins.Register(node);
        // Where the people in the rooms can ask for this phone to be woken, when push is on (see PushManager).
        if (_data.LoadPush() is { Registered: true } push) node.WakeAddressOfMine = push.WakeAddress;
        node.AttachmentChanged += update => UI(() => OnAttachmentChanged(update));
        node.FileTransferChanged += progress => UI(() => OnFileTransferChanged(progress));
        EmojiPictures.Reader = hash => node.ReadAttachment(hash);
        Yaparr.Plugins.Avalonia.ActivityPictures.Reader = hash => node.ReadAttachment(hash);
        node.AttachmentChanged += update => { if (update.State == AttachmentState.Ready) Yaparr.Plugins.Avalonia.ActivityPictures.NotifyArrived(update.Hash); };
        node.BlockChanged += (id, blocked) => UI(() => OnBlockChanged(id, blocked));
        node.AvatarChanged += account => UI(() => OnAvatarChanged(account));
        HookProfiles(node);
        AvatarBrushes.Source = account => _node?.AvatarOf(new PeerId(account));
        node.SyncedRoomChanged += OnSyncedRoomChanged;
        // The pins are read before any chat is added, so each lands in its place; later changes (here, or from another device) follow.
        _pins = new PinnedFirst(node.Pins);
        node.PinsChanged += () => UI(RefreshPins);
        StartSettingsSync(node);
        // A network that does not let UDP out: signed in to Yaparr Cloud, messages go through its gateway (if the person allows it).
        _ = new GatewayFallback(node, () => GatewayFallback.AccountOf(_data.LoadBackupServer()), () => _settings.GatewayWhenUdpBlocked, Log);
        node.DisplayNameChanged += OnDisplayNameChanged;
        node.RemovedFromAccount += () => UI(() => Notice?.Invoke(DeviceList.RemovedNotice));
        node.IncomingDirectChat += chat => UI(() => AddDirect(chat));
        node.DirectChatDeleted += OnDirectChatDeleted;
        node.GatewayStateChanged += _ => UI(() =>
        {
            // It carries messages and voice, not video: the share and watch buttons are greyed (ScreenGate), and a share or watch under way is ended.
            if (ScreenGate.Instance.Update(node.GatewayState) && ScreenGate.Instance.Blocked)
            {
                StopScreenShare();
                StopWatching();
                StopCamera();
            }
            GatewayChanged?.Invoke();
        });
        node.PeerConnected += _ => UI(SayConnection);
        node.PeerDisconnected += _ => UI(SayConnection);
        ReconcileFromAccount();
        node.RequirePostQuantum = _settings.RequirePostQuantum;   // before anyone can connect
        node.RefusedPeersChanged += () => UI(UpdateSync);
        node.ScreenDecodes = ScreenDecoder.DecodableFormats();
        Log("video formats this phone can play beyond H.264 and VP8: " + node.ScreenDecodes);
        node.Start();
        if (node.IsRemovedFromAccount) Notice?.Invoke(DeviceList.RemovedNotice);
        if (OperatingSystem.IsAndroidVersionAtLeast(24)) _networkWatch = NetworkWatch.Start(Android.App.Application.Context, node.NotifyNetworkChanged,
            metered => UI(() => { _metered = metered; UpdateRelaying(); }));
        _saveTimer.Start();
        _syncTimer.Tick += (_, _) => UpdateSync();
        _syncTimer.Start();
        StartCloudSync(node);
        StartMailbox(node);
        SayConnection();

        foreach (var stored in node.StoredDirectChats) AddDirect(stored);
        foreach (var priv in _settings.PrivateRooms.ToList())
        {
            try { await JoinKeyedRoomAsync(priv.Label, RoomKey.Parse(priv.Key), persist: false); }
            catch (FormatException) { }
        }
    }

    // Rooms that other devices of the account joined are rooms here too.
    private void ReconcileFromAccount()
    {
        if (_node == null) return;
        bool changed = false;
        foreach (var room in _node.SyncedRooms)
        {
            if (_settings.PrivateRooms.Any(r => r.Key == room.Key)) continue;
            // The same room under a newer key (its owner replaced the key on another device): keep the newer one.
            var same = RoomIdOf(room.Key) is { } id ? _settings.PrivateRooms.FirstOrDefault(r => RoomIdOf(r.Key) == id) : null;
            if (same != null) { if (EpochOf(room.Key) > EpochOf(same.Key)) { same.Key = room.Key; changed = true; } }
            else { _settings.PrivateRooms.Add(new PrivateRoomSetting { Label = room.Name, Key = room.Key }); changed = true; }
        }
        if (changed) _data.SaveSettings(_settings);
    }

    private static string? RoomIdOf(string key)
    {
        try { return RoomKey.Parse(key).RoomId; }
        catch (FormatException) { return null; }
    }

    // By the room: the saved key and the one in use can differ for a while after the owner replaces it.
    private static bool SameRoom(string saved, string? inUse) => inUse != null && (saved == inUse || RoomIdOf(saved) is { } id && id == RoomIdOf(inUse));

    private static int EpochOf(string key)
    {
        try { return RoomKey.Parse(key).Epoch; }
        catch (FormatException) { return 0; }
    }

    // ---- rooms ----

    /// <summary>The room an invite is for, if you are in it already (under this key or an older or newer one).</summary>
    public Chat? FindRoom(RoomKey key) =>
        _rooms.Values.FirstOrDefault(c => c.Invite != null && RoomIdOf(c.Invite) == key.RoomId);

    /// <summary>The direct chat with a person, if one is open.</summary>
    public Chat? FindDirect(PeerId person) => _directs.GetValueOrDefault(person.Value);

    /// <summary>Makes a new room that you own and opens it.</summary>
    public async Task<Chat> NewRoomAsync(string label)
    {
        var chat = await JoinKeyedRoomAsync(label, RoomKey.Generate(_node!.AccountId), persist: true);
        chat.Room?.RecordStart();   // the room's start: what makes the end of its history known for sure
        return chat;
    }

    /// <summary>Joins the room an invite is for, or opens it if you are in it already.</summary>
    public async Task<Chat> JoinWithInviteAsync(string label, string invite, bool group = false)
    {
        var key = RoomKey.Parse(invite);
        // Joined from an invitation to a group chat: shown as one here and on your other devices (AppSettings.GroupChats).
        if (group && GroupChats.Mark(_settings, key.RoomId)) _data.SaveSettings(_settings);
        if (_settings.PrivateRooms.FirstOrDefault(r => r.Key == key.ToString() || RoomIdOf(r.Key) == key.RoomId) is { } have
            && _rooms.Values.FirstOrDefault(c => c.Invite == have.Key) is { } existing)
            return existing;
        return await JoinKeyedRoomAsync(label, key, persist: true);
    }

    private async Task<Chat> JoinKeyedRoomAsync(string label, RoomKey key, bool persist)
    {
        var room = await _node!.JoinRoomAsync(key, label);
        if (_rooms.TryGetValue(room, out var existing)) return existing;
        if (persist)
        {
            _settings.PrivateRooms.Add(new PrivateRoomSetting { Label = label, Key = key.ToString() });
            _data.SaveSettings(_settings);
        }
        return AddRoom(room, label, key.ToString());
    }

    private Chat AddRoom(ChatRoom room, string label, string invite)
    {
        var chat = new Chat(label, room, null, invite);
        _rooms[room] = chat;
        room.MessageReceived += m => UI(() => OnMessage(chat, m));
        // The owner replaced the room's key: the saved invite and the one copied from here follow it, or a restart would be back on the dead one.
        room.SecretChanged += (_, after) => UI(() =>
        {
            SaveNewInvite(chat, after);
            Notice?.Invoke($"The key of \"{chat.Title}\" was replaced. The old invite no longer works; use \"Copy invite\" to share the new one.");
        });
        if (room.Invite != invite) SaveNewInvite(chat, room.Invite);   // it changed while the room was being joined
        room.ReactionsChanged += _ => UI(() => ScheduleReactions(chat));
        room.ActivityChanged += key => UI(() => RefreshActivity(chat, key));
        room.MessageEdited += key => UI(() => ApplyEdit(chat, key, room.GetMessage(key)));
        room.TypingChanged += () => UI(() => chat.SetTyping(room.Typing.Select(p => p.DisplayName).ToList()));
        room.ChannelsChanged += () => UI(() => RefreshChannels(chat, room));
        room.MemberJoined += _ => UI(() => ShowMembers(chat, room));
        room.MemberLeft += _ => UI(() => ShowMembers(chat, room));
        room.MemberRenamed += _ => UI(() => ShowMembers(chat, room));
        room.ModerationChanged += () => UI(() => Reload(chat, room));
        // History taken in from the account's kept copy (or messages it removed): the window is read again.
        room.HistoryChanged += () => UI(() => Reload(chat, room));
        room.VoiceChanged += () => UI(() => RefreshVoice(chat));
        room.OtherDeviceCallChanged += () => UI(() => RefreshVoice(chat));
        room.MediaGroupsChanged += () => UI(() => RefreshShares(chat));
        room.SoundsChanged += () => UI(() => SoundsChanged?.Invoke(chat));
        room.GifsChanged += () => UI(() => GifsChanged?.Invoke(chat));
        room.EarlierHistoryReceived += () => UI(() => OnEarlierArrived(chat));
        room.ChannelsChanged += () => UI(() => RefreshVoice(chat));
        room.VoiceChannelRemoved += id => UI(() => { if (_callChat == chat && chat.VoiceChannelId == id) LeaveVoice(); });
        // The owner took you out of voice, or out of the room, without banning you (see ChatRoom.KickFromVoice and RemoveFromRoom).
        room.VoiceKicked += () => UI(() =>
        {
            if (_callChat == chat) LeaveVoice();
            Notice?.Invoke($"The owner of \"{chat.Title}\" took you out of voice. You can join again whenever you like.");
        });
        room.RemovedFromRoom += () => UI(async () =>
        {
            string title = chat.Title;
            if (_callChat == chat) LeaveVoice();
            await LeaveAsync(chat);
            Notice?.Invoke($"The owner removed you from \"{title}\". You are not banned: to come back, open the room's invite again.");
        });

        foreach (var m in room.GetHistory()) AddHistoryLine(chat, m, room.RoomId);
        RefreshReactions(chat);
        RefreshChannels(chat, room);
        RefreshVoice(chat);
        if (_settings.RoomChannels.TryGetValue(room.RoomId, out var wanted) && chat.Channels.Any(c => c.Id == wanted)) chat.SelectChannel(wanted);
        ShowMembers(chat, room);
        Chats.Add(chat);
        Resort(chat);
        return chat;
    }

    private void SaveNewInvite(Chat chat, string invite)
    {
        chat.Invite = invite;
        if (_settings.PrivateRooms.FirstOrDefault(r => RoomIdOf(r.Key) == RoomIdOf(invite)) is { } saved && saved.Key != invite)
        {
            saved.Key = invite;
            _data.SaveSettings(_settings);
        }
    }

    private void RefreshChannels(Chat chat, ChatRoom room)
    {
        chat.Prefs = _settings;
        chat.DisappearChanged = SaveChannelChoices;
        chat.SetChannels(room.Channels);
    }

    // ---- your own choices for a room's channels (the same on all your devices, see ChannelPrefs) ----

    public bool RecentFirst(Chat chat) => chat.Room is { } room && ChannelPrefs.RecentFirst(_settings, room.RoomId);

    public void SetChannelFlag(Chat chat, string channel, ChannelFlag flag, bool on)
    {
        if (chat.Room is not { } room || !ChannelPrefs.Set(_settings, room.RoomId, channel, flag, on)) return;
        SaveChannelChoices();
        chat.Relayout();
    }

    public bool IsCategoryCollapsed(Chat chat, string category) => chat.Room is { } room && ChannelPrefs.IsCollapsed(_settings, room.RoomId, category);

    public void SetCategoryCollapsed(Chat chat, string category, bool on)
    {
        if (chat.Room is not { } room || !ChannelPrefs.SetCollapsed(_settings, room.RoomId, category, on)) return;
        SaveChannelChoices();
    }

    public void SetRecentFirst(Chat chat, bool on)
    {
        if (chat.Room is not { } room || !ChannelPrefs.SetRecentFirst(_settings, room.RoomId, on)) return;
        SaveChannelChoices();
        chat.Relayout();
    }

    private void SaveChannelChoices()
    {
        try { _data.SaveSettings(_settings); }
        catch (IOException) { }
    }

    // After another device changed a choice: every room again.
    private void RelayoutAll()
    {
        foreach (var chat in Chats) if (chat.IsRoom) chat.Relayout();
    }

    // ---- voice ----

    private VoiceCall? _call;
    private Chat? _callChat;
    private readonly HashSet<string> _speaking = new();

    /// <summary>What this phone's connection can send, as measured (bytes a second), or null until it has been.</summary>
    public long? UploadBytesPerSecond => _node?.MeasuredUploadBytesPerSecond;

    /// <summary>The room you are in voice in, or null.</summary>
    public Chat? VoiceChat => _callChat;

    /// <summary>Joins the room's voice channel on this phone, leaving the one you are in. Throws if the microphone cannot be opened.</summary>
    public void JoinVoice(Chat chat, Android.Content.Context context, string channelId = RoomChannels.DefaultVoice)
    {
        if (chat.Room is not { } room || _node == null) return;
        if (_callChat == chat && chat.VoiceChannelId == channelId) return;
        LeaveVoice();
        VoiceCall call;
        try { call = new VoiceCall(context, room, channelId, _settings); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            NoteForReport(LogTrigger.CallFailed, "could not join voice: " + ex.Message);
            throw;
        }
        _callStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        call.Interrupted += () => UI(() =>
        {
            if (_callChat is { } c) { c.Muted = true; Notice?.Invoke("Another app is using the audio, so your microphone is muted."); }
        });
        call.Session.SpeakingChanged += (id, speaking) => UI(() => OnSpeaking(id.Value, speaking));
        call.Session.SoundboardsMuted = _settings.SoundboardsMuted;
        foreach (var silenced in _settings.SoundboardMuted) call.Session.SetSoundboardMute(new PeerId(silenced), true);
        call.Session.SoundboardVolume = Math.Clamp(_settings.SoundboardVolume, 0, 200) / 100f;
        _call = call;
        _callChat = chat;
        chat.VoiceChannelId = channelId;
        chat.InVoice = true;
        chat.Muted = chat.Deafened = false;
        chat.RouteLabel = AudioRoutes.Label(call.Route);
        RefreshVoice(chat);
        CallChanged?.Invoke();
    }

    // ---- soundboard ----

    /// <summary>The room's soundboard changed (a sound was added, removed or finished arriving).</summary>
    public event Action<Chat>? SoundsChanged;

    /// <summary>The room's GIF shelf changed (a picture was added, removed or finished arriving).</summary>
    public event Action<Chat>? GifsChanged;

    public bool IsMine(GifInfo gif) => _node != null && _node.IsMyDevice(gif.Owner);

    /// <summary>You can remove a picture you added; an owner or admin can take any down.</summary>
    public bool CanRemoveGif(Chat chat, GifInfo gif) => IsMine(gif) || chat.Room is { MyRole: >= RoomRole.Admin };

    public void RemoveGif(Chat chat, GifInfo gif)
    {
        if (chat.Room is not { } room) return;
        if (IsMine(gif)) room.RemoveGif(gif.Id); else room.DeleteGif(gif.Id);
    }

    public IReadOnlyList<SoundInfo> SoundsOf(Chat chat) => chat.Room?.Sounds ?? Array.Empty<SoundInfo>();

    public bool IsMine(SoundInfo sound) => _node != null && _node.IsMyDevice(sound.Owner);

    /// <summary>You can remove a sound you added; an owner or admin can remove any.</summary>
    public bool CanRemoveSound(Chat chat, SoundInfo sound) => IsMine(sound) || chat.Room is { MyRole: >= RoomRole.Admin };

    /// <summary>Plays the sound into the voice channel, for everyone in it. False if you are not in voice, are deafened, or the sound has not finished arriving.</summary>
    public bool PlaySound(Chat chat, string id)
    {
        // The call is on another of your devices: the sound is played there.
        if (_callChat != chat && chat.CanControlOther && chat.Room is { } other) { _ = ReportAsync(other.PlaySoundOnOtherDeviceAsync(id)); return true; }
        return PlayHere(chat, id);
    }

    private bool PlayHere(Chat chat, string id) => _callChat == chat && _call != null && !_call.Session.Deafened && chat.Room is { } room && room.PlaySound(id);

    /// <summary>Makes a sound from the first 20 seconds of an audio file (WAV, MP3 or OGG) and adds it to the soundboard. Throws <see cref="ArgumentException"/> with a message for the person.</summary>
    public Task<SoundDraft> ReadSoundAsync(byte[] file) => Task.Run(() =>
    {
        var (samples, rate, channels) = AudioFiles.Decode(file);
        return new SoundDraft(samples, rate, channels);
    });

    /// <summary>Adds a sound made from part of a file (see <see cref="ReadSoundAsync"/>) to the soundboard.</summary>
    public void AddSound(Chat chat, SoundClip clip, string name) => chat.Room?.AddSound(name, clip);

    /// <summary>Plays a sound on this phone only, before or after it is on the soundboard.</summary>
    public void Preview(SoundClip clip) => VoiceAudio.PlayOnce(clip.ToSamples(), null);

    public bool Preview(Chat chat, SoundInfo sound)
    {
        if (chat.Room?.GetSound(sound.Id) is not { } clip) return false;
        Preview(clip);
        return true;
    }

    /// <summary>You can rename a sound you added; an owner or admin can rename any.</summary>
    public bool CanRenameSound(Chat chat, SoundInfo sound) => IsMine(sound) || chat.Room is { MyRole: >= RoomRole.Admin };

    public void RenameSound(Chat chat, SoundInfo sound, string name) => chat.Room?.RenameSound(sound.Id, name);

    /// <summary>Whether the sounds this person (an account) plays are silenced for you. Their voice is not affected.</summary>
    public bool IsSoundsSilenced(string account) => _settings.SoundboardMuted.Contains(account);

    /// <summary>Silences, or lets be heard again, the sounds one person plays from the soundboard. It is of the person, so it holds on all their devices and in every room.</summary>
    public void SetSoundsSilenced(string account, bool silenced)
    {
        var list = _settings.SoundboardMuted;
        if (silenced) { if (!list.Contains(account)) list.Add(account); }
        else list.Remove(account);
        _data.SaveSettings(_settings);
        _call?.Session.SetSoundboardMute(new PeerId(account), silenced);
        if (_callChat is { } chat) RefreshVoice(chat);
    }

    public async Task AddSoundAsync(Chat chat, byte[] file, string name)
    {
        if (chat.Room is not { } room) return;
        var clip = await Task.Run(() => AudioFiles.ToClip(file));
        room.AddSound(name, clip);
    }

    public void RemoveSound(Chat chat, SoundInfo sound)
    {
        if (chat.Room is not { } room) return;
        if (IsMine(sound)) room.RemoveSound(sound.Id); else room.DeleteSound(sound.Id);
    }

    /// <summary>Whether everybody's soundboard sounds are silenced for you.</summary>
    public bool SoundsSilenced => _settings.SoundboardsMuted;

    public void SilenceSounds(bool silenced)
    {
        _settings.SoundboardsMuted = silenced;
        _data.SaveSettings(_settings);
        if (_call != null) _call.Session.SoundboardsMuted = silenced;
    }

    /// <summary>Looks at the network again and explains in plain words what works and what does not (the same check as on the computer).</summary>
    public Task<NetworkCheckReport> CheckNetworkAsync() =>
        _node?.CheckNetworkAsync() ?? throw new InvalidOperationException("Yaparr has not finished starting yet.");

    /// <summary>A voice setting changed: the call that is going takes it at once.</summary>
    public void ApplyVoiceSettings()
    {
        _call?.ApplySettings(_settings);
    }

    /// <summary>A new name for you, on this phone and your other devices. Throws if it is empty.</summary>
    public void Rename(string name)
    {
        _node?.Rename(name);
        _settings.DisplayName = name.Trim();
        _data.SaveSettings(_settings);
    }

    public void LeaveVoice()
    {
        var call = _call;
        var chat = _callChat;
        // Before the call is taken apart, while its figures can still be read.
        if (call != null) NoteCallEnded(call.Session);
        _call = null;
        _callChat = null;
        _speaking.Clear();
        call?.Dispose();
        if (chat != null && _cameraChat == chat) StopCamera();
        // Watching a screen goes with being in the call.
        if (chat != null && _watchChat == chat) StopWatching();
        if (chat != null)
        {
            chat.InVoice = false;
            chat.Muted = chat.Deafened = false;
            RefreshVoice(chat);
            // Leaving the call ends a share that was going into it, unless another of your devices is still in it.
            if (_shareChat == chat && chat.Room is { CanShareScreen: false }) StopScreenShare();
        }
        if (chat != null) CallChanged?.Invoke();
    }

    public void ToggleMute()
    {
        if (_call == null || _callChat == null) return;
        _call.Session.Muted = !_call.Session.Muted;
        _callChat.Muted = _call.Session.Muted;
        RefreshVoice(_callChat);
        CallChanged?.Invoke();
    }

    public void ToggleDeafen()
    {
        if (_call == null || _callChat == null) return;
        _call.Session.Deafened = !_call.Session.Deafened;
        _callChat.Deafened = _call.Session.Deafened;
        RefreshVoice(_callChat);
        CallChanged?.Invoke();
    }

    // ---- the call on another of your devices (companion mode) ----

    /// <summary>The room whose call another of your devices holds and can be ordered from here (this phone is not in a call), or null.</summary>
    public Chat? OtherCallChat => _call == null ? Chats.FirstOrDefault(c => c.CanControlOther) : null;

    /// <summary>
    /// Mutes or unmutes, deafens or undeafens (each the other way round from how it is), or takes out of voice, the call another of your devices holds in this room. The state
    /// shown follows when the other device's own announcement arrives; a refusal or no answer is said at once.
    /// </summary>
    public void ControlOtherCall(Chat chat, CallCommand command)
    {
        if (chat.Room is not { } room || _callChat == chat) return;
        bool value = command switch { CallCommand.Mute => !chat.Muted, CallCommand.Deafen => !chat.Deafened, _ => true };
        _ = ReportAsync(room.ControlOtherDeviceCallAsync(command, value));
    }

    // Says at once, in a message, when an order for the call on your other device did not go through.
    private async Task ReportAsync(Task<CallControlResult> order)
    {
        CallControlResult result;
        try { result = await order.ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { result = CallControlResult.Unreachable; }
        if (result != CallControlResult.Done) UI(() => Notice?.Invoke(CompanionText.Of(result)));
    }

    /// <summary>How loud a person is made on your other device, and whether it has silenced them (100 and no when they are as received).</summary>
    public (int Percent, bool Silenced) OtherMixOf(Chat chat, string person) =>
        chat.Room is { } room && room.OtherDeviceMix.TryGetValue(new PeerId(person), out var mix) ? (mix.Percent, mix.Silenced) : (100, false);

    public void SetOtherVolume(Chat chat, string person, int percent) { if (chat.Room is { } room && _callChat != chat) _ = ReportAsync(room.SetOtherDeviceVolumeAsync(new PeerId(person), percent)); }

    public void SilenceOnOther(Chat chat, string person, bool silenced) { if (chat.Room is { } room && _callChat != chat) _ = ReportAsync(room.MuteOnOtherDeviceAsync(new PeerId(person), silenced)); }

    public void SwitchOtherChannel(Chat chat, string channel) { if (chat.Room is { } room && _callChat != chat) _ = ReportAsync(room.SwitchOtherDeviceChannelAsync(channel)); }

    /// <summary>The talk button went down: holds push-to-talk on the call another of your devices holds in this room, until <see cref="StopRemoteTalk"/>.</summary>
    public void StartRemoteTalk(Chat chat)
    {
        StopRemoteTalk();
        if (chat.Room is not { } room || _callChat == chat || !chat.CanTalkOther) return;
        var talk = room.HoldToTalkOnOtherDevice();
        _talk = talk;
        _talkChat = chat;
        chat.TalkingOther = true;
        talk.Ended += why => UI(() =>
        {
            // Refused, or the other device stopped answering: the button lets go, and the person is told why.
            if (!ReferenceEquals(_talk, talk)) return;
            StopRemoteTalk();
            Notice?.Invoke(CompanionText.Of(why));
        });
    }

    /// <summary>The talk button came up (or the screen went away, or the other device's call ended): lets go of the microphone there.</summary>
    public void StopRemoteTalk()
    {
        var talk = _talk;
        var chat = _talkChat;
        _talk = null;
        _talkChat = null;
        if (chat != null) chat.TalkingOther = false;
        talk?.Dispose();
    }

    // The notification's buttons: for the call on this phone, or else for the one on your other device.
    /// <summary>Whether there is a call to mute (here or on another device) and whether its microphone is muted, for the quick-settings tile.</summary>
    public (bool InCall, bool Muted) MuteTileState() =>
        _call != null ? (true, _call.Session.Muted) : OtherCallChat is { } chat ? (true, chat.Muted) : (false, false);

    public void MuteFromNotification() { if (_call != null) ToggleMute(); else if (OtherCallChat is { } chat) ControlOtherCall(chat, CallCommand.Mute); }
    public void DeafenFromNotification() { if (_call != null) ToggleDeafen(); else if (OtherCallChat is { } chat) ControlOtherCall(chat, CallCommand.Deafen); }
    public void LeaveFromNotification() { if (_call != null) LeaveVoice(); else if (OtherCallChat is { } chat) ControlOtherCall(chat, CallCommand.Leave); }

    /// <summary>Where the sound can go now, and which of those it goes to.</summary>
    public IReadOnlyList<(AudioRoute Route, string Label, bool Selected)> VoiceRoutes() =>
        _call == null ? Array.Empty<(AudioRoute, string, bool)>()
            : _call.AvailableRoutes().Select(r => (r, AudioRoutes.Label(r), r == _call.Route)).ToList();

    public void SelectRoute(AudioRoute route)
    {
        if (_call == null || _callChat == null) return;
        _call.Select(route);
        _callChat.RouteLabel = AudioRoutes.Label(_call.Route);
    }

    private void OnSpeaking(string id, bool speaking)
    {
        if (speaking) _speaking.Add(id); else _speaking.Remove(id);
        if (_callChat != null) foreach (var m in _callChat.VoiceMembers) m.Speaking = _speaking.Contains(m.Id);
    }

    /// <summary>Shows who is in the room's voice channel.</summary>
    private void RefreshVoice(Chat chat)
    {
        if (chat.Room is not { } room) return;
        var participants = room.VoiceParticipants;
        bool inCall = _callChat == chat;
        // The people in the channel you are in are shown as buttons that light up when they talk; the other channels just name who is there.
        var mine = new List<VoiceMember>();
        if (inCall)
            foreach (var p in participants.Where(p => p.Channel == chat.VoiceChannelId))
            {
                string account = (p.Peer.AccountId ?? p.Peer.Id).Value;
                mine.Add(new VoiceMember(p.Peer.Id.Value, p.Peer.DisplayName, p.IsSelf) { Account = account, Muted = p.Muted, Deafened = p.Deafened, Speaking = _speaking.Contains(p.Peer.Id.Value), SoundsSilenced = !p.IsSelf && IsSoundsSilenced(account) });
            }
        // Not in the call here, but another of your devices is: the same people are shown, lit up when that device says they are talking (companion mode).
        var other = inCall ? null : room.OtherDeviceCall;
        if (other != null)
        {
            var talking = room.OtherDeviceSpeaking.Select(p => p.Value).ToHashSet();
            foreach (var p in participants.Where(p => p.Channel == other.Channel))
                mine.Add(new VoiceMember(p.Peer.Id.Value, p.Peer.DisplayName, p.Peer.Id == other.Device) { Muted = p.Muted, Deafened = p.Deafened, Speaking = talking.Contains(p.Peer.Id.Value) });
        }
        chat.OtherCallText = Yaparr.AppCore.CompanionText.Of(other);
        chat.OtherCallChannel = other?.Channel ?? "";
        // The other device's buttons show its state; this phone's own are not in use then (and are gone as soon as this phone is in the call itself).
        if (inCall) { chat.CanControlOther = false; chat.CanTalkOther = false; chat.TalkHint = ""; }
        else
        {
            var theirs = other == null ? null : participants.FirstOrDefault(p => p.Peer.Id == other.Device);
            chat.Muted = theirs?.Muted ?? false;
            chat.Deafened = theirs?.Deafened ?? false;
            bool before = chat.CanControlOther;
            chat.CanControlOther = other is { CanControl: true };
            chat.CanTalkOther = other is { CanControl: true, PushToTalk: true };
            chat.TalkHint = Yaparr.AppCore.CompanionText.TalkHint(other);
            if (!chat.CanTalkOther && _talkChat == chat) StopRemoteTalk();
            // The notification names the call and its state, so it is made again when they change.
            string key = other == null ? "" : other.Device.Value + "|" + chat.Muted + "|" + chat.Deafened + "|" + chat.CanControlOther;
            if (key != chat.OtherCallKey) { chat.OtherCallKey = key; CallChanged?.Invoke(); }
        }
        var channels = new List<VoiceChannelVm>();
        foreach (var c in room.Channels.Where(c => c.Kind == ChannelKind.Voice).OrderBy(c => c.Order))
        {
            var names = participants.Where(p => p.Channel == c.Id).Select(p => p.IsSelf ? "You" : p.Peer.DisplayName).ToList();
            channels.Add(new VoiceChannelVm(c.Id, c.Name) { MembersText = names.Count == 0 ? "No one" : string.Join(", ", names), HasPeople = names.Count > 0, InCall = inCall && chat.VoiceChannelId == c.Id, CanSwitchThere = other is { CanControl: true } && c.Id != other.Channel });
        }
        chat.SetVoice(channels, mine);
        // Another of your devices is in the call and this one is not: this phone can still share its screen into it.
        chat.InVoiceElsewhere = !inCall && room.CanShareScreen;
        RefreshShares(chat);
    }

    /// <summary>Puts the line under the title back to who is here, after something else was said there.</summary>
    public void RefreshStatus(Chat chat)
    {
        if (chat.Room is { } room) ShowMembers(chat, room);
        else chat.Status = chat.IsNotes ? "Only you: kept on all your devices" : "Direct chat";
    }

    private void ShowMembers(Chat chat, ChatRoom room)
    {
        int others = PeopleOf(chat).Count;
        chat.Status = others == 0 ? "Just you here" : others == 1 ? "1 other here" : others + " others here";
    }

    // Moderation removed a message: show the history as it is now.
    internal void ShowBan(Chat chat) => chat.Banned = _node != null && chat.Room is { } room && room.IsBanned(_node.AccountId);

    private void Reload(Chat chat, ChatRoom room)
    {
        ShowBan(chat);
        var keep = chat.CurrentChannel;
        chat.ResetMessages();
        foreach (var m in room.GetHistory()) AddHistoryLine(chat, m, room.RoomId, counted: false);
        RefreshReactions(chat);
        chat.SelectChannel(keep);
    }

    /// <summary>The people of a room other than you, one entry for each person however many devices they have.</summary>
    public IReadOnlyList<Person> PeopleOf(Chat chat)
    {
        if (_node == null || chat.Room == null) return Array.Empty<Person>();
        var people = new Dictionary<string, Person>();
        foreach (var p in chat.Room.Members)
        {
            if (_node.IsMyDevice(p.Id)) continue;
            bool cloud = _node.UsesCloud(p.Account);
            var link = _node.GetLink(p.Account);
            var custom = _node.StatusOf(p.Account);
            var profile = _node.ProfileOf(p.Account);
            people.TryAdd(p.Account.Value, new Person(p.DisplayName, p.Account.Value, RoleText(chat.Room.RoleOf(p.Account)),
                PeerStatus.Text(link, true, p.IsRelayed, cloud), custom == null ? "" : ProfileText.StatusLine(custom),
                profile?.Bio ?? "", profile == null ? "" : string.Join("\n", profile.Links)));
        }
        return people.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // ---- roles, bans and blocks ----

    private static string RoleText(RoomRole role) => role switch { RoomRole.Owner => "Owner", RoomRole.Admin => "Admin", _ => "" };

    /// <summary>The person who wrote a message, with their role in the room.</summary>
    public Person SenderOf(Chat chat, ChatMessage m) =>
        new(m.From.DisplayName, m.From.Account.Value, chat.Room is { } room ? RoleText(room.RoleOf(m.From.Account)) : "");

    private static bool IsAdminRole(string role) => role == "Admin";

    /// <summary>Only the owner can appoint and remove admins (not another owner, and not themselves).</summary>
    public bool CanSetAdmin(Chat chat, Person person) =>
        chat.Room is { MyRole: RoomRole.Owner } && _node != null && person.Id != _node.AccountId.Value && person.Role != "Owner";

    public void SetAdmin(Chat chat, Person person, bool admin) => chat.Room?.SetAdmin(new PeerId(person.Id), admin);

    public bool IsAdmin(Person person) => IsAdminRole(person.Role);

    /// <summary>An owner or admin can ban an ordinary member (not an admin or the owner, and not themselves).</summary>
    public bool CanBan(Chat chat, Person person) =>
        chat.Room is { MyRole: >= RoomRole.Admin } && _node != null && person.Id != _node.AccountId.Value && person.Role.Length == 0;

    public void Ban(Chat chat, Person person) => chat.Room?.Ban(new PeerId(person.Id), person.Name);

    /// <summary>Whether this message can be reported to the people who run its room (see <see cref="RoomReport"/>).</summary>
    public bool CanReport(Chat chat, Line line) =>
        !line.Mine && line.Source is { } message && chat.Room is { } room && _node != null && RoomReport.CanReport(_node, room, message);

    /// <summary>Reports a message as a direct message to each person who runs the room, and shows it in those chats. Returns what to tell the reporter.</summary>
    public async Task<string> SendRoomReportAsync(Chat chat, ChatMessage message, string reason)
    {
        if (_node == null || chat.Room is not { } room) return "";
        var result = await RoomReport.SendAsync(_node, room, message, reason);
        foreach (var (to, _) in result.Sent)
        {
            var direct = _node.GetDirectChat(to);
            var told = AddDirect(direct);
            foreach (var m in direct.History) { var line = ToLine(m); if (told.Add(line)) TrackFile(line); }
            Resort(told);
        }
        return result.Notice;
    }

    /// <summary>Only the owner can take someone out of the room without banning them (not themselves, not the owner).</summary>
    public bool CanRemove(Chat chat, Person person) =>
        chat.Room is { MyRole: RoomRole.Owner } && _node != null && person.Id != _node.AccountId.Value && person.Role != "Owner";

    public void RemoveFromRoom(Chat chat, Person person) => chat.Room?.RemoveFromRoom(new PeerId(person.Id), person.Name);

    public void Unban(Chat chat, string accountId) => chat.Room?.Unban(new PeerId(accountId));

    /// <summary>Gives the room a new key, for these people (owner only). The saved invite follows (see <see cref="ChatRoom.SecretChanged"/>).</summary>
    public void ReplaceRoomKey(Chat chat, IReadOnlyCollection<PeerId> recipients) => chat.Room?.RotateSecret(recipients);

    /// <summary>The people banned from the room (anyone can see them, an admin can lift the ban).</summary>
    public IReadOnlyList<Person> BannedPeople(Chat chat) =>
        chat.Room?.Banned.Select(b => new Person(b.Name, b.Account.Value)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList() ?? new List<Person>();

    /// <summary>A block is yours alone: you stop seeing and hearing them, in every room, on all your devices.</summary>
    public void Block(string accountId, string name)
    {
        if (_node == null) return;
        if (_settings.BlockedPeers.All(b => b.Id != accountId))
            _settings.BlockedPeers.Add(new KnownPeer { Id = accountId, Name = name, LastSeen = DateTimeOffset.Now });
        _data.SaveSettings(_settings);
        _node.Block(new PeerId(accountId));
    }

    public void Unblock(string accountId) => _node?.Unblock(new PeerId(accountId));

    public IReadOnlyList<Person> BlockedPeople() =>
        _node?.BlockedPeers.Select(p => new Person(_settings.BlockedPeers.FirstOrDefault(b => b.Id == p.Value)?.Name is { Length: > 0 } n ? n : "Unknown name", p.Value))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList() ?? new List<Person>();

    // The node reports every change, so the saved list follows it.
    private void OnBlockChanged(PeerId id, bool blocked)
    {
        if (!blocked && _settings.BlockedPeers.RemoveAll(b => b.Id == id.Value) > 0) _data.SaveSettings(_settings);
    }

    /// <summary>Whether you can delete this message for everyone: an owner or admin, or the author, in a room that has an owner.</summary>
    public bool CanDelete(Chat chat, Line line) => chat.Room is { Owner: not null } room && !line.IsMarker && (room.MyRole >= RoomRole.Admin || line.Mine);

    /// <summary>Deletes a message for everyone in the room (owners and admins only).</summary>
    public void DeleteMessage(Chat chat, Line line)
    {
        if (chat.Room is { } room && !line.IsMarker) room.DeleteMessage(line.Id);
    }

    /// <summary>Whether this message is a note in Notes to self, which can be deleted (for good, on all your devices).</summary>
    public bool CanDeleteNote(Chat chat, Line line) => chat.Direct is { IsNotes: true } && line.Source != null;

    /// <summary>Deletes a note for good on every device of your account, and takes it off the screen.</summary>
    public void DeleteNote(Chat chat, Line line)
    {
        if (chat.Direct is { IsNotes: true } direct && line.Source is { } note && direct.DeleteNote(note.Id)) chat.Remove(line);
    }

    // Notes that were deleted on another of your devices (or came off the kept history) are taken off the screen.
    private static void DropDeletedNotes(Chat chat)
    {
        if (chat.Direct is not { IsNotes: true } direct) return;
        var shown = chat.AllLines.Where(l => l.Source != null).ToList();
        if (shown.Count == 0) return;
        var gone = direct.DeletedNotesAmong(shown.Select(l => l.Source!.Id));
        foreach (var line in shown) if (gone.Contains(line.Source!.Id)) chat.Remove(line);
    }

    /// <summary>The people who can be named in the chat: everyone in the room but you.</summary>
    public IReadOnlyList<Person> Mentionable(Chat chat) => PeopleOf(chat);

    /// <summary>A new name for the room, for you only: others see the name they gave it. Kept with the room.</summary>
    public void RenameRoom(Chat chat, string label)
    {
        label = label.Trim();
        if (label.Length == 0 || chat.Room == null) return;
        chat.Title = label;
        if (_settings.PrivateRooms.FirstOrDefault(r => SameRoom(r.Key, chat.Invite)) is { } saved)
        {
            saved.Label = label;
            _data.SaveSettings(_settings);
        }
    }

    /// <summary>Leaves the room here and on your other devices.</summary>
    public async Task LeaveAsync(Chat chat)
    {
        if (chat.Room is { } room)
        {
            try { await room.LeaveAsync(); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { Notice?.Invoke("Could not leave cleanly: " + ex.Message); }
            _rooms.Remove(room);
            if (_settings.PrivateRooms.RemoveAll(r => SameRoom(r.Key, chat.Invite)) > 0) _data.SaveSettings(_settings);
        }
        else if (chat.Direct is { } direct)
        {
            _directs.Remove(direct.PeerId.Value);
        }
        if (_open == chat) { _open = null; RefreshWatch(); }
        Notifications.RemoveChat(KeyOf(chat));
        if (chat.IsRoom && OperatingSystem.IsAndroidVersionAtLeast(26)) Notifier.ForgetSound(Android.App.Application.Context, KeyOf(chat));
        Chats.Remove(chat);
    }

    // Another of your devices joined or left a room.
    private void OnSyncedRoomChanged(SyncedRoom room, bool joined) => UI(async () =>
    {
        try
        {
            if (joined)
            {
                if (_rooms.Values.Any(c => c.Invite == room.Key || (c.Room != null && c.Room.RoomId == RoomIdOf(room.Key)))) return;
                if (!_settings.PrivateRooms.Any(r => r.Key == room.Key)) { _settings.PrivateRooms.Add(new PrivateRoomSetting { Label = room.Name, Key = room.Key }); _data.SaveSettings(_settings); }
                await JoinKeyedRoomAsync(room.Name, RoomKey.Parse(room.Key), persist: false);
                Notice?.Invoke($"Joined \"{room.Name}\" because you joined it on another device.");
            }
            // By the room, not the invite: the key may have been replaced since either of the two was saved.
            else if (_rooms.Values.FirstOrDefault(c => c.Room?.RoomId == RoomIdOf(room.Key)) is { } chat)
            {
                await LeaveAsync(chat);
                Notice?.Invoke($"Left \"{room.Name}\" because you left it on another device.");
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException) { }
    });

    private void OnDisplayNameChanged(string name) => UI(() =>
    {
        _settings.DisplayName = name;
        _data.SaveSettings(_settings);
    });

    // ---- direct chats ----

    /// <summary>Opens a chat with a person, finding them first. Can take a minute if they only just came online.</summary>
    public async Task<Chat> OpenDirectAsync(PeerId person)
    {
        var chat = await _node!.OpenDirectChatAsync(person, _cts.Token);
        return AddDirect(chat);
    }

    /// <summary>A chat was taken off the list because it was deleted, here or on another of your devices.</summary>
    public event Action<Chat>? ChatRemoved;

    /// <summary>
    /// Deletes a direct chat and its history, here and on your other devices (the other person keeps theirs; a message from them starts it again). The chat
    /// leaves the list when the node says it is gone (<see cref="ChatRemoved"/>). False for the chat with yourself.
    /// </summary>
    public bool DeleteDirect(Chat chat) => chat.Direct is { IsNotes: false } direct && _node != null && _node.DeleteDirectChat(direct.PeerId);

    private void OnDirectChatDeleted(DirectChat direct) => UI(async () =>
    {
        if (!_directs.TryGetValue(direct.PeerId.Value, out var chat)) return;
        await LeaveAsync(chat);
        ChatRemoved?.Invoke(chat);
    });

    /// <summary>Shows again how far each direct chat was read by the other person, after read receipts were turned on or off.</summary>
    public void RefreshTheyRead()
    {
        foreach (var chat in _directs.Values)
            if (chat.Direct is { } direct) chat.SetTheyRead(direct.TheyReadUpTo);
    }

    private Chat AddDirect(DirectChat direct)
    {
        if (_directs.TryGetValue(direct.PeerId.Value, out var existing)) return existing;
        var chat = new Chat(direct.DisplayName, null, direct, null);
        _directs[direct.PeerId.Value] = chat;
        direct.MessageReceived += m => UI(() => OnMessage(chat, m));
        direct.ReactionsChanged += _ => UI(() => ScheduleReactions(chat));
        direct.ActivityChanged += key => UI(() => RefreshActivity(chat, key));
        direct.MessageEdited += key => UI(() => ApplyEdit(chat, key, direct.GetMessage(key)));
        direct.TypingChanged += () => UI(() => chat.SetTyping(direct.IsTyping ? new[] { direct.DisplayName } : Array.Empty<string>()));
        direct.TheyReadChanged += () => UI(() => chat.SetTheyRead(direct.TheyReadUpTo));
        chat.SetTheyRead(direct.TheyReadUpTo);
        direct.EarlierHistoryReceived += () => UI(() => OnEarlierArrived(chat));
        // History taken in from the account's kept copy: what is missing from the window is added (a direct message is never removed by it).
        direct.HistoryChanged += () => UI(() => { foreach (var m in direct.History) { var l = ToLine(m); if (chat.Add(l)) TrackFile(l); } DropDeletedNotes(chat); RefreshReactions(chat); });
        // Another of your devices read it: nothing here is new any more.
        direct.ReadChanged += () => UI(chat.ClearAllUnread);
        var readUpTo = direct.ReadUpTo;
        foreach (var m in direct.History)
        {
            var line = ToLine(m);
            if (!chat.Add(line)) continue;
            TrackFile(line);
            if (!line.Mine && (readUpTo == null || m.Timestamp > readUpTo)) chat.NoteUnread(null);
        }
        RefreshReactions(chat);
        chat.Status = direct.IsNotes ? "Only you: kept on all your devices" : "Direct chat";
        chat.IsOnline = !direct.IsNotes && _node?.ConnectedPeers.Any(p => (p.AccountId ?? p.Id).Value == direct.PeerId.Value) == true;
        Chats.Add(chat);
        Resort(chat);
        return chat;
    }

    // ---- messages ----

    // An edit arrived (or was made here): the line shows the new words.
    private static void ApplyEdit(Chat chat, string key, ChatMessage? edited)
    {
        if (edited is { Edited: true } && chat.FindByKey(key) is { } line) line.ApplyEdit(edited.Parts.Body);
    }

    /// <summary>Whether the words of this message can be changed: it is yours, plain words, in a room or a chat with someone.</summary>
    public bool CanEdit(Chat chat, Line line) =>
        line is { Mine: true, HasPoll: false, HasFile: false, Invite: null, IsMarker: false } && line.Attachment == null && !line.Id.StartsWith("marker:", StringComparison.Ordinal)
        && (chat.Room != null || chat.Direct is { IsNotes: false });

    /// <summary>Changes the words of one of your messages (see <see cref="ChatRoom.EditMessage"/>); everyone sees them with "(edited)".</summary>
    public async Task EditAsync(Chat chat, Line line, string text)
    {
        if (chat.Room is { } room) await room.EditMessage(line.Id, text, line.Channel == RoomChannels.DefaultText ? null : line.Channel);
        else if (chat.Direct is { } direct) await direct.EditMessage(line.Id, text);
    }

    private Line ToLine(ChatMessage m)
    {
        bool mine = _node != null && _node.IsMyDevice(m.From.Id);
        var parts = m.Parts;
        var invite = m.Invite;
        var friend = m.Friend;
        // A call is a line in the chat ("Ana is calling", "Missed call from Ana"), not an invitation to a room.
        string? callLine = m.Ring != null ? DirectCalls.Line(mine, m.From.DisplayName, missed: !DirectCalls.IsRinging(m.Timestamp, DateTimeOffset.UtcNow)) : null;
        if (callLine != null) invite = null;
        var line = new Line(m.Key, m.From.DisplayName, callLine ?? (invite != null || friend != null ? "" : m.File != null ? m.FileCaption : m.Attachment != null ? parts.Body : m.Body), m.Timestamp, mine, m.Channel, m)
        {
            Invite = invite,
            Friend = friend,
            FriendOpen = friend is { Kind: FriendMessageKind.Ask } && !mine && Friends.StateOf(_settings, m.From.Account.Value) == FriendStates.AskedYou,
            SentHere = _node != null && m.From.Id == _node.Id, Edited = m.Edited,
            Poll = parts.Poll, PluginActivity = parts.Activity, ReplyKey = parts.ReplyTo, Mentions = parts.Mentions, Card = parts.Preview, Emoji = parts.Emoji, DisappearAfter = parts.DisappearAfter,
            MentionsMe = _node != null && !mine && (m.Room != null && _rooms.Keys.FirstOrDefault(r => r.Name == m.Room) is { } named
                ? named.Names(m, _node.AccountId)
                : parts.Mentions.Any(x => x.Account == _node.AccountId)),
        };
        if (parts.Activity != null) SetUpActivity(line, m);
        return line;
    }

    // A message of the history that came while the app was shut: unread when it is newer than what was seen in its channel.
    private void AddHistoryLine(Chat chat, ChatMessage m, string roomId, bool counted = true)
    {
        var line = ToLine(m);
        if (line.Friend is { Kind: FriendMessageKind.Remove }) { ReceiveFriendMessage(chat, line, m); return; }
        if (m.CallEnd != null) return;   // the end of a call is not shown
        if (!chat.Add(line)) return;
        TrackPicture(line);
        TrackFile(line);
        ReceiveFriendMessage(chat, line, m);
        if (!counted || line.Mine || m.Channel is not { } channel) return;
        if (_marks.IsUnread(roomId, channel, m.Timestamp.ToUnixTimeMilliseconds())) chat.NoteUnread(channel, line.MentionsMe);
    }

    private void OnMessage(Chat chat, ChatMessage m)
    {
        var line = ToLine(m);
        // That someone took you off their friends changes the list and nothing else: it is not shown, not counted and not announced.
        if (line.Friend is { Kind: FriendMessageKind.Remove }) { ReceiveFriendMessage(chat, line, m); return; }
        // The end of a call (declined, or the caller gave up) only stops the ringing: it is not shown, counted or announced.
        if (m.CallEnd is { } callEnd) { ReceiveCallEnd(chat, m, callEnd); return; }
        if (!chat.Add(line)) return;
        TrackPicture(line);
        TrackFile(line);
        bool shown = _open == chat && (!chat.IsRoom || (m.Channel ?? RoomChannels.DefaultText) == chat.CurrentChannel);
        if (shown) MarkRead(chat);
        else if (!line.Mine) chat.NoteUnread(m.Channel, line.MentionsMe);
        Resort(chat);
        if (chat.Room is { } arrivedIn && ChannelPrefs.RecentFirst(_settings, arrivedIn.RoomId)) chat.Relayout();
        ReceiveFriendMessage(chat, line, m);
        if (ReceiveRing(chat, line, m)) return;
        Notify(chat, line, m);
    }

    // ---- notifications ----

    /// <summary>The key a notification carries to say which chat to open: the room's id, or the other person's id.</summary>
    public static string KeyOf(Chat chat) => chat.Room?.RoomId ?? chat.Direct?.PeerId.Value ?? "";

    /// <summary>The chat a notification was for, or null (it was left or removed).</summary>
    public Chat? FindChat(string key) => key.Length == 0 ? null : Chats.FirstOrDefault(c => KeyOf(c) == key);

    /// <summary>Whether a room notifies for every message, not only mentions and replies.</summary>
    public bool NotifiesAll(Chat chat) => chat.Room is { } room && _settings.NotifyAllRooms.Contains(room.RoomId);

    /// <summary>Whether a room is muted: nothing from it notifies, not even a mention or a reply.</summary>
    public bool IsMuted(Chat chat) => chat.Room is { } room && _settings.MutedRooms.Contains(room.RoomId);

    public void SetMuted(Chat chat, bool muted)
    {
        if (chat.Room is not { } room) return;
        if (muted) { if (!_settings.MutedRooms.Contains(room.RoomId)) _settings.MutedRooms.Add(room.RoomId); }
        else _settings.MutedRooms.Remove(room.RoomId);
        try { _data.SaveSettings(_settings); }
        catch (IOException) { }
        if (muted && OperatingSystem.IsAndroidVersionAtLeast(26)) Notifier.Clear(Android.App.Application.Context, KeyOf(chat));
    }

    public void SetNotifiesAll(Chat chat, bool all)
    {
        if (chat.Room is not { } room) return;
        if (all) { if (!_settings.NotifyAllRooms.Contains(room.RoomId)) _settings.NotifyAllRooms.Add(room.RoomId); }
        else _settings.NotifyAllRooms.Remove(room.RoomId);
        try { _data.SaveSettings(_settings); }
        catch (IOException) { }
    }

    private void Notify(Chat chat, Line line, ChatMessage m)
    {
        if (line.Invite != null && !line.Mine && !chat.IsRoom) RecordInvite(chat, line, m);
        bool replyToMe = line.ReplyKey is { } key && chat.FindByKey(key) is { Mine: true };
        // A chat that another of your devices (the computer) has open in front of you needs no notification here.
        bool shownElsewhere = _node is { } node && (chat.Room is { } room ? node.SiblingIsViewing(room.RoomId, m.Channel, null) : chat.Direct is { } direct && node.SiblingIsViewing(null, null, direct.PeerId));
        var facts = new NotificationPolicy.Message(!chat.IsRoom, line.Mine, line.MentionsMe, replyToMe, NotifiesAll(chat), DateTimeOffset.UtcNow - m.Timestamp, shownElsewhere,
            IsMuted(chat) || (chat.Room is { } inRoom && m.Channel is { } inChannel && !ChannelPrefs.Counts(_settings, inRoom.RoomId, inChannel, line.MentionsMe)));
        // The list of notifications keeps what would have been one, whether or not Android is allowed to show it (the setting, the permission).
        if (!NotificationPolicy.ShouldNotify(facts, AppHost.InForeground, notificationsOn: true)) return;
        bool gif = line.Attachment?.Mime == "image/gif";
        var body = line.Source?.Ring != null ? "Is calling you" : line.Friend is { } friend ? Friends.Short(friend.Kind, false) : line.Invite is { } invited ? $"Invited you to \"{invited.Name}\"" : line.HasFile ? "Sent a file: " + line.FileName : NotificationPolicy.Body(line.Text, line.Attachment != null, gif);
        if (body.Length == 0) body = "New message";
        // An invitation has its own entry, with buttons (see RecordInvite).
        if (line.Invite == null) Notifications.Add(new NotificationEntry
        {
            Time = m.Timestamp.ToUnixTimeMilliseconds(),
            ChatKey = KeyOf(chat),
            IsRoom = chat.IsRoom,
            Title = chat.Title,
            Sender = line.Who,
            Body = body,
            Channel = chat.IsRoom ? (m.Channel ?? RoomChannels.DefaultText) : null,
            MessageKey = m.Key,
            Mentioned = line.MentionsMe || replyToMe,
        });
        if (!_settings.NotifyMessages || _node is { DoNotDisturb: true } || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;   // Do Not Disturb: nothing is posted
        Notifier.Message(Android.App.Application.Context, KeyOf(chat), chat.Title, line.Who, body, !chat.IsRoom, m.Channel);
    }

    // An invitation that has just come in is listed in the notifications, with Join and Decline, whether or not the app is open. (An old one, from the history, is only in its chat.)
    private void RecordInvite(Chat chat, Line line, ChatMessage m)
    {
        if (line.Invite is not { } invite || DateTimeOffset.UtcNow - m.Timestamp > NotificationPolicy.Fresh) return;
        if (_settings.PrivateRooms.Any(r => r.Key == invite.Key)) return;   // already in that room, with that key
        Notifications.Add(new NotificationEntry
        {
            Kind = NotificationKinds.Invite,
            Time = m.Timestamp.ToUnixTimeMilliseconds(),
            ChatKey = KeyOf(chat),
            IsRoom = false,
            Title = invite.Name,
            Sender = line.Who,
            MessageKey = m.Key,
            Invite = invite.Key,
            Group = invite.Group,
            Read = _open == chat && AppHost.InForeground,
        });
    }

    /// <summary>Invites the person of a direct chat to a room by sending its key in that chat. They choose whether to join.</summary>
    public async Task SendInviteAsync(Chat chat, Chat room)
    {
        if (room.Invite is not { } key || room.Room is not { } inRoom) return;
        await SendInviteTextAsync(chat, new RoomInvite(key, RoomInvite.CleanName(room.Title), GroupChats.Is(_settings, inRoom.RoomId)));
    }

    /// <summary>The people a group chat can be made with: those of your direct chats and the members of your rooms now, not blocked, not you; friends first, then by name.</summary>
    public IReadOnlyList<(PeerId Id, string Name)> PeopleForGroup()
    {
        if (_node is not { } node) return Array.Empty<(PeerId, string)>();
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var room in _rooms.Keys)
            foreach (var member in room.Members) all[member.Account.Value] = member.DisplayName;
        foreach (var chat in _directs.Values)
            if (chat.Direct is { IsNotes: false } direct) all[direct.PeerId.Value] = direct.DisplayName;
        return all.Where(p => p.Key != node.AccountId.Value && !node.IsBlocked(new PeerId(p.Key)))
            .Select(p => (new PeerId(p.Key), p.Value))
            .OrderBy(p => Friends.AreFriends(_settings, p.Item1.Value) ? 0 : 1).ThenBy(p => p.Item2, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Makes a group chat with these people (see <see cref="GroupChats"/>): a room named after everyone in it, and an invitation to each in their direct chat. Returns the chat
    /// and how many invitations could not be sent.
    /// </summary>
    public async Task<(Chat Chat, int NotSent)> NewGroupChatAsync(IReadOnlyList<(PeerId Id, string Name)> people)
    {
        var node = _node!;
        var name = GroupChats.NameFor(node.DisplayName, people.Select(p => p.Name).ToList());
        var key = RoomKey.Generate(node.AccountId);
        if (GroupChats.Mark(_settings, key.RoomId)) _data.SaveSettings(_settings);
        var chat = await JoinKeyedRoomAsync(name, key, persist: true);
        chat.Room?.RecordStart();
        var invite = new RoomInvite(key.ToString(), name, Group: true);
        int notSent = 0;
        foreach (var person in people)
        {
            try
            {
                var direct = await OpenDirectAsync(person.Id);
                await SendInviteTextAsync(direct, invite);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException) { notSent++; }
        }
        return (chat, notSent);
    }

    private async Task SendInviteTextAsync(Chat chat, RoomInvite invite)
    {
        if (_node is not { } node || chat.Direct is not { } direct) return;
        var text = invite.ToText();
        var id = await direct.SendAsync(text);
        var line = new Line(ChatMessage.KeyOf(node.Id, id), node.DisplayName, "", DateTimeOffset.Now, mine: true, null, OwnMessage(chat, id, text, null, null)) { Invite = invite };
        chat.Add(line);
        Resort(chat);
    }

    /// <summary>The rooms you are in that have a key to give, except this one.</summary>
    public IReadOnlyList<Chat> RoomsToInviteTo(Chat? except) => Chats.Where(c => c.IsRoom && c.Invite != null && c != except).ToList();

    /// <summary>The messages that were worth a notification while the app was not on the screen, kept until they are seen (see <see cref="NotificationLog"/>).</summary>
    public NotificationLog Notifications { get; }

    private void SaveNotifications()
    {
        if (!Notifications.Dirty) return;
        try { _data.SaveNotifications(Notifications.ForSaving); Notifications.Saved(); }
        catch (IOException) { }
    }

    // ---- pictures ----

    private readonly Dictionary<string, List<Line>> _pictureLines = new();

    // A picture is shown as soon as it is on the phone; one that is not is fetched from whoever has it (or waits for a tap when it is big).
    private void TrackPicture(Line line)
    {
        if (line.Attachment is not { } a) return;
        if (!_pictureLines.TryGetValue(a.Hash, out var list)) _pictureLines[a.Hash] = list = new List<Line>();
        list.Add(line);
        line.PictureStatus = "Loading picture\u2026";
        _ = LoadPictureAsync(line, force: false);
    }

    private async Task LoadPictureAsync(Line line, bool force)
    {
        if (_node is not { } node || line.Source == null || line.Attachment is not { } a) return;
        try
        {
            if (!node.HasAttachment(a.Hash))
            {
                var state = await node.FetchAttachmentAsync(line.Source, force);
                if (state != AttachmentState.Ready) { UI(() => ApplyState(line, new AttachmentUpdate(a.Hash, state, 0, a.Size))); return; }
            }
            await ShowPictureAsync(line, a.Hash);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log("picture: " + ex.Message);
            UI(() => line.PictureStatus = "Couldn't load the picture. Tap to try again.");
        }
    }

    // The picture is decoded at about the width the list shows it, so a screenful of pictures stays small.
    private async Task ShowPictureAsync(Line line, string hash)
    {
        var node = _node;
        byte[]? animation = null;
        var image = await Task.Run(() =>
        {
            var bytes = node?.ReadAttachment(hash);
            if (bytes == null) return null;
            if (ImageSniffer.TryRead(bytes, out var info) && info.Mime == "image/gif" && info.Frames > 1) animation = bytes;
            try
            {
                using var ms = new MemoryStream(bytes);
                return (Avalonia.Media.Imaging.Bitmap?)Avalonia.Media.Imaging.Bitmap.DecodeToWidth(ms, 720);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { return null; }
        });
        UI(() =>
        {
            if (image != null) { line.Picture = image; line.Animation = animation; }
            else line.PictureStatus = "Couldn't show the picture.";
        });
    }

    private void OnAttachmentChanged(AttachmentUpdate update)
    {
        // The picture of a custom emoji a message uses has arrived: the words are drawn again with it.
        if (update.State == AttachmentState.Ready)
        {
            foreach (var line in _rooms.Values.Concat(_directs.Values).SelectMany(c => c.AllLines).Where(l => l.Emoji != null && l.Emoji.Any(e => e.Hash == update.Hash)).ToList())
                line.RaiseEmoji();
            // ...and the same for a custom emoji someone put on a message as a reaction.
            foreach (var line in _rooms.Values.Concat(_directs.Values).SelectMany(c => c.AllLines).Where(l => l.Reactions.Any(c => c.Custom?.Hash == update.Hash)).ToList())
                line.RaiseReactionPictures(update.Hash);
        }
        if (!_pictureLines.TryGetValue(update.Hash, out var list)) return;
        foreach (var line in list.ToList())
        {
            if (update.State == AttachmentState.Ready) _ = ShowPictureAsync(line, update.Hash);
            else ApplyState(line, update);
        }
    }

    private static void ApplyState(Line line, AttachmentUpdate update)
    {
        if (line.HasPicture) return;
        line.PictureStatus = update.State switch
        {
            AttachmentState.Fetching => update.Total > 0 && update.Received > 0 ? $"Downloading {update.Received * 100 / update.Total}%" : "Downloading\u2026",
            AttachmentState.NeedsConfirmation => $"Tap to download ({Size(line.Attachment?.Size ?? update.Total)})",
            AttachmentState.Unavailable => "Not available right now. Tap to try again.",
            _ => "Loading picture\u2026",
        };
    }

    private static string Size(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";

    /// <summary>A picture that is not here: fetch it now, whatever its size (a tap on it).</summary>
    public void DownloadPicture(Line line)
    {
        if (line.HasPicture || line.Attachment == null) return;
        line.PictureStatus = "Downloading\u2026";
        _ = LoadPictureAsync(line, force: true);
    }

    /// <summary>The picture as it was sent, for showing big or saving; null if it is not on the phone.</summary>
    private EmojiShelf? _emojiShelf;

    /// <summary>Your own custom emoji: pictures kept on this phone, each under a name you write as :name:.</summary>
    internal EmojiShelf OwnEmoji => _emojiShelf ??= new EmojiShelf(_data.EmojiDirectory);

    /// <summary>Whether this is this phone's own id (the one that added a picture to a room's list can take it off again).</summary>
    public bool IsThisDevice(PeerId id) => _node != null && id == _node.Id;
    /// <summary>Whether a device is this one or another of the same account's.</summary>
    public bool IsMyDevice(PeerId id) => _node != null && _node.IsMyDevice(id);

    // The custom emoji a message's words use, ready to travel with it: yours first, then the room's. A name that is neither is only words.
    private List<CustomEmoji> CustomEmojiFor(Chat chat, string text)
    {
        var used = new List<CustomEmoji>();
        if (_node == null) return used;
        foreach (var name in CustomEmojiRules.NamesIn(text).Take(CustomEmojiRules.MaxPerMessage))
        {
            var bytes = OwnEmoji.Read(name);
            if (bytes == null && chat.Room is { } room && room.Emoji.FirstOrDefault(e => e.Name == name) is { Available: true } info) bytes = room.GetGif(info.Id);
            if (bytes == null) continue;
            try { used.Add(_node.PrepareEmoji(name, bytes)); }
            catch (ArgumentException) { }
        }
        return used;
    }

    private GifShelf? _shelf;

    /// <summary>The GIF shelf: pictures kept on this phone to send again.</summary>
    internal GifShelf Shelf => _shelf ??= new GifShelf(_data.ShelfDirectory);

    public byte[]? PictureBytes(Line line) => line.Attachment is { } a ? _node?.ReadAttachment(a.Hash) : null;

    /// <summary>Shrinks a picture for sending (also dropping camera and location details), sends it with <paramref name="caption"/> to the chat, and shows it.</summary>
    public async Task SendPictureAsync(Chat chat, byte[] original, string fileName, string caption, string? replyKey = null)
    {
        if (_node is not { } node) return;
        var prepared = await Task.Run(() => ImageTools.Prepare(original, fileName));
        var attachment = await node.RelayAttachmentAsync(node.PrepareAttachment(prepared.Bytes, prepared.FileName, prepared.Thumbnail), chat.Room, chat.Direct?.PeerId);
        var timer = chat.Disappear;
        var text = attachment.ToText(caption, replyKey, timer);
        string id;
        string? channel = null;
        if (chat.Room is { } room)
        {
            channel = chat.CurrentChannel;
            id = channel == RoomChannels.DefaultText ? await room.SendAsync(text) : await room.SendAsync(text, channel);
        }
        else id = await chat.Direct!.SendAsync(text);
        var line = new Line(ChatMessage.KeyOf(node.Id, id), node.DisplayName, caption, DateTimeOffset.Now, mine: true, channel, OwnMessage(chat, id, text, channel, attachment)) { Attachment = attachment, ReplyKey = replyKey, DisappearAfter = timer };
        if (chat.Add(line))
        {
            if (!_pictureLines.TryGetValue(attachment.Hash, out var list)) _pictureLines[attachment.Hash] = list = new List<Line>();
            list.Add(line);
            await ShowPictureAsync(line, attachment.Hash);
        }
        Resort(chat);
    }

    // A message just sent from this phone, as the library would hand it back: what deleting it needs.
    private ChatMessage OwnMessage(Chat chat, string id, string text, string? channel, Attachment? attachment) =>
        new(new PeerInfo(_node!.Id, _node.DisplayName, null, AccountId: _node.AccountId), chat.Room?.Name, id, text, DateTimeOffset.Now, Attachment: attachment, Channel: channel);

    /// <summary>Sends a message to the chat, in the channel on show (or in <paramref name="channelId"/>, for a reply from a notification, which answers in the channel the message came in).</summary>
    public async Task SendAsync(Chat chat, string text, string? replyKey = null, IReadOnlyCollection<Mention>? mentions = null, string? channelId = null)
    {
        if (_node == null) return;
        string id;
        string? channel = null;
        var preview = await PreviewForAsync(chat, text);
        // The custom emoji the words use go with the message, so everyone sees them whether they are yours or the room's.
        var emoji = CustomEmojiFor(chat, text);
        var timer = chat.Disappear;
        if (chat.Room is { } room)
        {
            channel = channelId != null && chat.Channels.Any(c => c.Id == channelId) ? channelId : chat.CurrentChannel;
            id = await room.SendAsync(text, channel == RoomChannels.DefaultText ? null : channel, replyKey, mentions, preview, emoji, timer);
        }
        else id = await chat.Direct!.SendAsync(text, replyKey, preview, emoji, timer);
        chat.Add(new Line(ChatMessage.KeyOf(_node.Id, id), _node.DisplayName, text, DateTimeOffset.Now, mine: true, channel, OwnMessage(chat, id, text, channel, null))
            { ReplyKey = replyKey, Mentions = mentions?.ToList() ?? new List<Mention>(), Card = preview, Emoji = emoji.Count == 0 ? null : emoji, DisappearAfter = timer });
        Resort(chat);
    }

    /// <summary>Asks a poll in the chat, in the channel on show.</summary>
    public async Task SendPollAsync(Chat chat, Poll poll, string? replyKey = null)
    {
        if (_node == null) return;
        var text = MessageEnvelope.Wrap("", replyKey, null, poll: poll);
        string id;
        string? channel = null;
        if (chat.Room is { } room)
        {
            channel = chat.CurrentChannel;
            // The text is already wrapped (it carries the poll), so it goes as it is.
            id = channel == RoomChannels.DefaultText ? await room.SendAsync(text) : await room.SendAsync(text, channel);
        }
        else id = await chat.Direct!.SendAsync(text);
        var line = new Line(ChatMessage.KeyOf(_node.Id, id), _node.DisplayName, poll.Words, DateTimeOffset.Now, mine: true, channel, OwnMessage(chat, id, text, channel, null)) { ReplyKey = replyKey, Poll = poll };
        chat.Add(line);
        line.SetReactions(Array.Empty<ReactionSummary>(), _node.AccountId);
        Resort(chat);
    }

    private LinkPreviewFetcher? _previewFetcher;

    // The card for the first web link in the words, or null: no link, previews are off, or the page could not be read in a few seconds.
    // The message is signed with its card, so the card has to be ready before it goes.
    private async Task<LinkPreview?> PreviewForAsync(Chat chat, string text)
    {
        if (!_settings.LinkPreviews || LinkPreview.FirstLink(text) is not { } link) return null;
        var before = chat.Status;
        chat.Status = "Getting a preview of the link\u2026";
        try
        {
            _previewFetcher ??= new LinkPreviewFetcher();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            // A page that could not be read still gets a card with the name of its site.
            return await _previewFetcher.FetchAsync(link, cts.Token) ?? LinkPreview.Basic(link);
        }
        catch (OperationCanceledException) { return LinkPreview.Basic(link); }
        finally { chat.Status = before; }
    }

    // The chat with the newest message goes first, below the pinned ones.
    // The whole list is put in order each time (not just the one chat moved up), so no chat is left where an earlier order put it. Notes to self is like any other chat.
    private void Resort(Chat chat) => ArrangePins();

    // ---- pins ----

    // Pinned chats stay above the others, in the order the person set. The pins belong to the account (ChatNode.Pins), so they are the same on the computer app and on
    // the person's other phones; the others keep the order they have (newest message first).
    private PinnedFirst _pins = new(Array.Empty<PinnedConversation>());

    private void RefreshPins()
    {
        if (_node is not { } node) return;
        _pins = new PinnedFirst(node.Pins);
        ArrangePins();
    }

    private void ArrangePins()
    {
        foreach (var chat in Chats) chat.IsPinned = _pins.IsPinned(chat.IsRoom, chat.PinId);
        PinnedFirst.Apply(Chats, c => _pins.RankOf(c.IsRoom, c.PinId), c => c.LastActivity);
    }

    /// <summary>Pins the chat (after the ones pinned already), or takes it off the pinned ones.</summary>
    public void TogglePin(Chat chat)
    {
        if (_node is not { } node || chat.PinId is not { } id) return;
        if (chat.IsPinned) node.Unpin(chat.IsRoom, id); else node.Pin(chat.IsRoom, id);
    }

    // The pinned chats in the order they are shown, as the node holds them.
    private List<PinnedConversation> PinsShown()
    {
        if (_node is not { } node) return new();
        var held = node.Pins;
        return Chats.Where(c => c.IsPinned && c.PinId != null)
            .Select(c => held.FirstOrDefault(p => p.IsRoom == c.IsRoom && p.Id == c.PinId))
            .OfType<PinnedConversation>().ToList();
    }

    /// <summary>Whether a pinned chat can go one place up (<paramref name="step"/> -1) or down (1) among the pinned ones.</summary>
    public bool CanMovePin(Chat chat, int step)
    {
        var shown = PinsShown();
        int at = shown.FindIndex(p => p.IsRoom == chat.IsRoom && p.Id == chat.PinId);
        return chat.IsPinned && at >= 0 && at + step >= 0 && at + step < shown.Count;
    }

    /// <summary>Moves a pinned chat one place up (<paramref name="step"/> -1) or down (1) among the pinned ones.</summary>
    public void MovePin(Chat chat, int step)
    {
        if (_node is not { } node || !chat.IsPinned || chat.PinId is not { } id) return;
        var shown = PinsShown();
        int at = shown.FindIndex(p => p.IsRoom == chat.IsRoom && p.Id == id);
        int to = at + step;
        if (at < 0 || to < 0 || to >= shown.Count) return;
        var (after, before) = PinnedFirst.Neighbours(shown, shown[at], to);
        node.MovePin(chat.IsRoom, id, after, before);
    }

    // ---- what is on show ----

    /// <summary>The chat has been opened: what was unread in the channel on show is read.</summary>
    public void Open(Chat chat)
    {
        _open = chat;
        ShowBan(chat);
        RefreshWatch();
        chat.SetNewLine(chat.UnreadIn());
        MarkRead(chat);
        Notifications.MarkChatRead(KeyOf(chat));
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) Notifier.Clear(Android.App.Application.Context, KeyOf(chat));
    }

    public void Close()
    {
        _open = null;
        StopRemoteTalk();
        RefreshWatch();
        Save();
    }

    /// <summary>
    /// Asks for who is speaking in the call another of your devices is in, but only while the room is open and the app is in front: it is for showing on the screen
    /// and costs nothing when no one looks. Call when the room on show or the app's being in front changes.
    /// </summary>
    public void RefreshWatch()
    {
        // A button held on a screen that goes away is let go of.
        if (!AppHost.InForeground) StopRemoteTalk();
        var wanted = AppHost.InForeground ? _open?.Room : null;
        if (ReferenceEquals(wanted, _watching)) return;
        _watching?.WatchOtherDeviceCall(false);
        _watching = wanted;
        wanted?.WatchOtherDeviceCall(true);
    }

    /// <summary>Shows another text channel of the open room.</summary>
    public void SelectChannel(Chat chat, string channel)
    {
        chat.SelectChannel(channel);
        if (chat.Room is { } room && !(_settings.RoomChannels.TryGetValue(room.RoomId, out var have) && have == channel))
        {
            _settings.RoomChannels[room.RoomId] = channel;
            _channelChoiceDirty = true;
        }
        chat.SetNewLine(chat.UnreadIn());
        MarkRead(chat);
    }

    private void MarkRead(Chat chat)
    {
        chat.ClearUnread();
        if (chat.Room is { } room) _marks.Mark(room.RoomId, chat.CurrentChannel);
        else chat.Direct?.MarkRead();
    }

    /// <summary>Everything in the chat is read, in all its channels (a long press on it in the list), on your other devices too.</summary>
    public void MarkAllRead(Chat chat)
    {
        if (chat.Room is { } room)
        {
            foreach (var channel in chat.UnreadChannels) _marks.Mark(room.RoomId, channel);
            _marks.Mark(room.RoomId, chat.CurrentChannel);
        }
        else chat.Direct?.MarkRead();
        chat.ClearAllUnread();
        Notifications.MarkChatRead(KeyOf(chat));
        if (OperatingSystem.IsAndroidVersionAtLeast(26)) Notifier.Clear(Android.App.Application.Context, KeyOf(chat));
        Save();
    }

    /// <summary>Every chat is read.</summary>
    public void MarkEverythingRead()
    {
        foreach (var chat in Chats.Where(c => c.UnreadChannels.Count > 0).ToList()) MarkAllRead(chat);
    }

    /// <summary>Something is unread somewhere (a muted channel counts too, so it can be cleared).</summary>
    public bool AnythingUnread => Chats.Any(c => c.UnreadChannels.Count > 0);

    /// <summary>Writes what has been read and the channel on show to the settings.</summary>
    /// <summary>Tells the people in the rooms where to ask for this phone to be woken (null: nowhere, push is off).</summary>
    public void SetWakeAddress(string? address)
    {
        try { _node!.WakeAddressOfMine = address; }
        catch (ArgumentException) { /* an address that is not a wake address is not given out */ }
    }

    // This phone is on the list of your devices, under the phone's own name until it is given another, and its last-seen time is brought up to date now and then.
    private void TouchThisDevice()
    {
        if (_node is not { } node) return;
        var phone = Android.OS.Build.Model ?? "";
        var maker = Android.OS.Build.Manufacturer ?? "";
        var name = phone.StartsWith(maker, StringComparison.OrdinalIgnoreCase) || maker.Length == 0 ? phone : maker + " " + phone;
        if (DeviceList.Touch(_settings, node.Id.Value, name, DeviceList.Phone, DateTimeOffset.UtcNow))
            try { _data.SaveSettings(_settings); } catch (IOException) { }
    }

    public void Save()
    {
        TouchThisDevice();
        if (!_marks.Dirty && !_channelChoiceDirty) return;
        _marks.Saved();
        _channelChoiceDirty = false;
        try { _data.SaveSettings(_settings); }
        catch (IOException) { }
    }

    // The name, rooms and blocks are kept the same on all devices through the server too (AccountCloudSync): soon after the app opens, every few minutes, and a few
    // seconds after a change (a burst of changes is one sync). It does nothing until this phone is signed in to a server and has a recovery code.
    private void StartCloudSync(ChatNode node)
    {
        _cloudTimer.Tick += (_, _) => _ = RunCloudSyncAsync();
        _cloudTimer.Start();
        _cloudSoon.Tick += (_, _) => { _cloudSoon.Stop(); _ = RunCloudSyncAsync(); };
        node.AccountChanged += () => UI(() => { _cloudSoon.Stop(); _cloudSoon.Start(); });
        DispatcherTimer.RunOnce(() => _ = RunCloudSyncAsync(), TimeSpan.FromSeconds(20));
        // Automatic backups: every few minutes, and once soon after the app opens so a change made while it was closed does not wait. It does nothing unless the
        // person is signed in to a server, has a recovery code and has it turned on.
        _autoBackupTimer.Tick += (_, _) => _ = RunAutoBackupAsync();
        _autoBackupTimer.Start();
        DispatcherTimer.RunOnce(() => _ = RunAutoBackupAsync(), TimeSpan.FromSeconds(45));
    }

    // The mailbox of each room on the server (MailboxSync): what was written here is left there, locked, for members who are away, and what others left for this phone is
    // fetched: soon after the session starts, every few minutes, a few seconds after something is written here, and when a push wakes the phone. It does nothing until the
    // phone is signed in to a server.
    private void StartMailbox(ChatNode node)
    {
        node.MailboxEnabled = _data.LoadBackupServer().SignedIn;
        node.MailboxLeaving = _settings.LeaveForAbsent;
        // A small cloud next to the names of people who use Yaparr Cloud (what they say about themselves, see ChatNode.UsesCloud).
        Line.CloudCheck = account => account.Length == 64 && account.All(Uri.IsHexDigit) && _node?.UsesCloud(new PeerId(account)) == true;
        node.CloudUsersChanged += () => UI(() => { foreach (var chat in Chats) foreach (var line in chat.AllLines) line.RaiseCloud(); });
        _mailboxTimer.Tick += (_, _) => _ = RunMailboxAsync();
        _mailboxTimer.Start();
        _mailboxSoon.Tick += (_, _) => { _mailboxSoon.Stop(); _ = RunMailboxAsync(); };
        node.MailboxQueued += () => UI(() => { _mailboxSoon.Stop(); _mailboxSoon.Start(); });
        DispatcherTimer.RunOnce(() => _ = RunMailboxAsync(), TimeSpan.FromSeconds(3));
    }

    // The settings that are the same on every device (muted rooms, a room's sound, whether messages notify, see SettingsSync) travel as entries of the account: what the
    // account holds is taken in when the session starts, what another device changes is applied as it comes, and what is saved here goes to the account.
    private SettingsPush? _settingsPush;
    private Action<AppSettings>? _settingsSaved;

    private void StartSettingsSync(ChatNode node)
    {
        var push = _settingsPush = new SettingsPush(node);
        if (push.Seed(_settings)) { _data.SaveSettings(_settings); node.MailboxLeaving = _settings.LeaveForAbsent; }
        if (_settingsSaved != null) _data.SettingsSaved -= _settingsSaved;
        _settingsSaved = saved => UI(() => push.Local(saved));
        _data.SettingsSaved += _settingsSaved;
        node.SettingChanged += (name, value) => UI(() =>
        {
            if (!push.Remote(_settings, name, value)) return;
            _data.SaveSettings(_settings);
            node.MailboxLeaving = _settings.LeaveForAbsent;
            RelayoutAll();
            RefreshFriendBubbles();
            foreach (var chat in Chats) chat.TimerChangedElsewhere();
        });
    }

    /// <summary>The person turned leaving messages for people who are away on or off (Settings > Yaparr Cloud).</summary>
    /// <summary>The person switched "use Yaparr Cloud when UDP is blocked" on or off: off lets the gateway go now; on has the next look at the network use it if it is needed.</summary>
    public void SetGatewayAllowed(bool on)
    {
        _settings.GatewayWhenUdpBlocked = on;
        if (_node == null) return;
        if (!on) _ = _node.DisconnectGatewayAsync();
        else _node.NotifyNetworkChanged();
    }

    /// <summary>Why this phone is not helping others connect just now, though the setting says it may: null when nothing holds it back.</summary>
    public string? RelayPausedBecause =>
        !_settings.RelayForOthers && !_settings.RelayForFriends ? null
        : _metered ? "Paused now: this phone is on mobile data or another metered network."
        : _powerSave ? "Paused now: battery saver is on."
        : null;

    /// <summary><see cref="RelayPausedBecause"/> may say something else now.</summary>
    public event Action? RelayingChanged;

    // The setting, held back on a network that counts data and while the phone is saving its battery: passing others' traffic on spends both.
    private bool MayRelayNow() => _settings.RelayForOthers && !_metered && !_powerSave;
    private bool MayRelayForFriendsNow() => _settings.RelayForFriends && !_metered && !_powerSave;

    /// <summary>Tells the node whether to relay, after the setting, the network or battery saver changed.</summary>
    public void UpdateRelaying()
    {
        if (_node is { } node && node.RelayForOthers != MayRelayNow())
        {
            node.RelayForOthers = MayRelayNow();
            Log(MayRelayNow() ? "relaying for others again" : "not relaying for others: " + (_metered ? "metered network" : _powerSave ? "battery saver" : "turned off"));
        }
        if (_node is { } friendsNode) friendsNode.RelayForFriends = MayRelayForFriendsNow();
        RelayingChanged?.Invoke();
    }

    public void SetRequirePostQuantum(bool on)
    {
        _settings.RequirePostQuantum = on;
        if (_node == null) return;
        _node.RequirePostQuantum = on;
        UpdateSync();   // the notices over the chats
    }

    public void SetLeaveForAbsent(bool on)
    {
        _settings.LeaveForAbsent = on;
        if (_node != null) _node.MailboxLeaving = on;
    }

    /// <summary>Leaves what was written here in the mailboxes and reads them for what was left: now (after a push, or a sign-in).</summary>
    public void MailboxNow() => UI(() => _ = RunMailboxAsync());

    private async Task RunMailboxAsync()
    {
        if (_node is not { } node || Interlocked.Exchange(ref _mailboxBusy, 1) == 1) return;
        try { await Task.Run(() => MailboxSync.RunAsync(_data, node, log: Log, cancel: _cts.Token)); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log("mailbox: " + ex.Message); }
        finally { Interlocked.Exchange(ref _mailboxBusy, 0); }
    }

    private async Task RunAutoBackupAsync()
    {
        try { await Task.Run(() => AppHost.Auto.CheckAsync(_cts.Token)); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log("automatic backup: " + ex.Message); }
    }

    private async Task RunCloudSyncAsync()
    {
        if (_node is not { } node) return;
        try
        {
            await Task.Run(() => AccountCloudSync.RunAsync(_data, node, log: Log, cancel: _cts.Token, progress: p => UI(() =>
            {
                // Only when there is a good deal to do: a few pieces come and go without a banner.
                _cloudProgress = p.Total < 3 || p.Done >= p.Total ? null : ($"Syncing your account\u2026 {p.Done} of {p.Total}", (double)p.Done / p.Total);
                UpdateSync();
            })));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log("sync: " + ex.Message); }
        finally { UI(() => { if (_cloudProgress != null) { _cloudProgress = null; UpdateSync(); } }); }      // a sync that stopped half way leaves no banner behind
    }

    public void Dispose()
    {
        _cloudTimer.Stop();
        _cloudSoon.Stop();
        _autoBackupTimer.Stop();
        _mailboxTimer.Stop();
        _mailboxSoon.Stop();
        _saveTimer.Stop();
        _syncTimer.Stop();
        _closing = true;
        _reportSoon.Stop();
        _reportRetry.Stop();
        _reports?.Note(LogTrigger.AppClosed);
        LeaveVoice();
        // Written to disk now; if the process ends before it has gone, it goes at the next start.
        FlushAndSendReports();
        Save();
        _cts.Cancel();
        _networkWatch?.Stop();
        _networkWatch = null;
        _powerWatch?.Stop();
        _powerWatch = null;
        _node?.Dispose();
        _node = null;
        _historyStore?.Dispose();
        _historyStore = null;
        _rooms.Clear();
        _directs.Clear();
        Chats.Clear();
    }
}
