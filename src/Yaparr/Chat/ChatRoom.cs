using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Yaparr.Identity;

namespace Yaparr.Chat;

public sealed class ChatRoom : IActivityHost
{
    private readonly ChatNode _node;
    internal readonly ConcurrentDictionary<PeerId, ChatNode.PeerState> MemberStates = new();

    // Replaced when the owner replaces the room's secret; everything that has to stay the same across that goes by Key.
    private volatile RoomKey _secret;

    internal ChatRoom(ChatNode node, string name, RoomKey secret)
    {
        _node = node;
        _secret = secret;
        Name = name;
        Key = secret.RoomId;
    }

    public string Name { get; }

    // When this device first looked for the room, and the last time a member was asked for, or sent, the messages it is missing.
    private readonly long _startedAt = Environment.TickCount64;
    internal long SyncRequestedAt, HistoryReceivedAt;

    // While earlier history has been asked for (see RequestEarlierHistory): until when, and the time before which messages that come are that history, not news.
    internal long BackfillUntil, BackfillBefore;

    /// <summary>
    /// Messages from before what this device holds arrived from other members, because they were asked for with <see cref="RequestEarlierHistory"/>. They are
    /// kept, not shown as new messages: read them with <see cref="GetEarlierHistory"/>.
    /// </summary>
    public event Action? EarlierHistoryReceived;
    internal void RaiseEarlierHistory() => EarlierHistoryReceived?.Invoke();

    /// <summary>
    /// Messages disappeared because their timer ran out (<see cref="Disappearing"/>): their keys (<see cref="ChatMessage.Key"/>). They are gone from the store, so they are no longer
    /// handed out; a screen should remove them. A device that is closed when a timer runs out removes them when it next opens the room.
    /// </summary>
    public event Action<IReadOnlyList<string>>? MessagesExpired;
    internal void RaiseExpired(IReadOnlyList<string> keys) => MessagesExpired?.Invoke(keys);

    /// <summary>History was taken into the store from the account's kept copy (sync) or messages were removed by it: what is shown should be read again.</summary>
    public event Action? HistoryChanged;
    internal void RaiseHistoryChanged() => HistoryChanged?.Invoke();

    /// <summary>
    /// Asks the connected members of the room (up to three) for the messages before the one with the key <paramref name="beforeKey"/> (<see cref="ChatMessage.Key"/>),
    /// in a text channel, when this device has nothing earlier. They answer with what they hold; it is kept and <see cref="EarlierHistoryReceived"/> is raised.
    /// Returns how many members were asked: 0 when nobody is connected, history sync is off, or the message is not held.
    /// </summary>
    public int RequestEarlierHistory(string? channel, string beforeKey) => _node.RequestEarlierHistory(this, channel, beforeKey);

    /// <summary>
    /// When the room began, if its owner's signed start record is held here (a room made with a version that writes one; the record travels with the history like any
    /// message, but is never shown). Null for any other room, or until the record has come: then the end of the history can only be a guess. Once this is set and nothing
    /// earlier is held, the history is at its beginning (<see cref="HistoryPage.AtStart"/>).
    /// </summary>
    public DateTimeOffset? StartedAt => _node.RoomStartOf(this);

    /// <summary>The owner writes the room's start record, once, right after making the room. Nothing happens for a room you do not own, one with no owner, or one that has a record already.</summary>
    public void RecordStart() => _node.WriteRoomStart(this);

    /// <summary>
    /// Where the room is in getting going on this device, for showing that something is happening. A room that has been looked for for a
    /// minute with no one found is <see cref="RoomSyncState.NoOneOnline"/>, which is not a problem: it is just quiet.
    /// </summary>
    public RoomSyncState SyncState
    {
        get
        {
            long now = Environment.TickCount64;
            if (MemberStates.IsEmpty && Indirect.IsEmpty) return now - _startedAt < RoomSyncTimes.GiveUpFindingMs ? RoomSyncState.FindingMembers : RoomSyncState.NoOneOnline;
            long last = Math.Max(SyncRequestedAt, HistoryReceivedAt);
            return last > 0 && now - last < RoomSyncTimes.QuietMs ? RoomSyncState.LoadingHistory : RoomSyncState.Ready;
        }
    }

    internal RoomHistory History { get; set; } = null!;

    /// <summary>
    /// The newest messages of each text channel (<see cref="ChatNode.InitialHistoryPerChannel"/> of them), oldest first. Everything said in the room is kept;
    /// earlier messages are read with <see cref="GetEarlierHistory"/>.
    /// </summary>
    public IReadOnlyList<ChatMessage> GetHistory() => _node.GetHistory(this);

    /// <summary>
    /// The messages of a text channel before the message with the key <paramref name="beforeKey"/> (<see cref="ChatMessage.Key"/>), oldest first, up to
    /// <paramref name="count"/> of them, for scrolling back through the history.
    /// </summary>
    public HistoryPage GetEarlierHistory(string? channel, string beforeKey, int count = 100) => _node.GetEarlierHistory(this, channel, beforeKey, Math.Clamp(count, 1, 500));

    /// <summary>Where the room is found now: derived from the current secret, so it changes when the secret is replaced.</summary>
    internal byte[] Topic => _secret.Topic;

    /// <summary>What the room is, for good: the topic of its first secret. History, admins, bans, channels and every signature are tied to it.</summary>
    internal string Key { get; }

    /// <summary>The room's identity for good (see <see cref="RoomKey.RoomId"/>).</summary>
    public string RoomId => Key;

    /// <summary>The room key as text.</summary>
    internal string SecretText => _secret.ToString();

    internal RoomKey CurrentKey => _secret;

    /// <summary>How many times the owner has replaced the room's secret.</summary>
    public int Epoch => _secret.Epoch;

    /// <summary>The invite for the room as it is now. After the secret has been replaced, the old invite no longer works; give out this one.</summary>
    public string Invite => _secret.ToString();

    internal string? RekeyHash;
    internal readonly object RekeyGate = new();

    // The secrets this room had before, newest first, and the order that replaced the last one. They let us find, and hand the new
    // secret to, listed people who were away when it was replaced and still come looking under an old one.
    internal readonly List<PreviousKey> PreviousKeys = new();
    internal StoredRekey? LastRekey;

    // Everyone seen in this room, by account, so the owner can give the new secret to people who are not online when it is replaced.
    internal readonly Dictionary<string, RosterEntry> Roster = new();
    internal readonly object RosterGate = new();
    internal bool RosterDirty;

    internal void SwitchTo(RoomKey key) => _secret = key;

    /// <summary>
    /// People who would get the new secret from <see cref="RotateSecret"/>: everyone this device has seen in the room (most recent first, up to
    /// 256), online or not, except yourself and anyone banned or blocked. Someone who is away gets it when they come back.
    /// </summary>
    public IReadOnlyList<RotationCandidate> RotationCandidates => _node.GetRotationCandidates(this);

    /// <summary>
    /// Everyone this device has seen in the room, here now or not, one entry per person (not per device), without you. The ones who
    /// are away come from the room's memory of who has been in it, which a room made by an earlier version, one with no owner, does not keep.
    /// </summary>
    public IReadOnlyList<RoomPerson> People => _node.GetRoomPeople(this);

    /// <summary>
    /// Replaces the room's secret (owner only) and gives the new one to <paramref name="recipients"/>, by account. Everyone else, banned people
    /// included, is locked out: they can no longer find the room or talk in it, which a ban alone cannot do. Anyone who is not online now has to be
    /// given <see cref="Invite"/> some other way. Returns the new invite.
    /// </summary>
    public string RotateSecret(IReadOnlyCollection<PeerId> recipients) => _node.RotateSecret(this, recipients);

    /// <summary>The secret was replaced, here or by the owner; the arguments are the old and the new invite. Remember the new one.</summary>
    public event Action<string, string>? SecretChanged;
    internal void RaiseSecretChanged(string oldInvite, string newInvite) => SecretChanged?.Invoke(oldInvite, newInvite);

    internal string RefFor(byte[] sessionId, PeerId prover) => RefForKey(_secret, sessionId, prover);

    internal static string RefForKey(RoomKey key, byte[] sessionId, PeerId prover)
    {
        var data = sessionId.Concat(Encoding.UTF8.GetBytes(prover.Value)).ToArray();
        return Convert.ToBase64String(HMACSHA256.HashData(key.AuthKey, data));
    }

    internal readonly ConcurrentDictionary<PeerId, PeerInfo> Indirect = new();
    internal readonly Dictionary<PeerId, PresenceEntry> Presence = new();
    internal readonly Dictionary<PeerId, VoiceEntry> Voice = new();
    internal readonly ConcurrentDictionary<string, MediaGroup> Media = new();
    internal long VoiceTreeWantedSince, VoiceTreeLowSince;
    // The root of the voice tree we were attached to and when we saw the tree go: that member is left out when choosing who starts the next one.
    internal Yaparr.Identity.PeerId? VoiceTreeLastRoot;
    internal long VoiceTreeLostAt;
    internal Yaparr.Voice.VoiceSession? ActiveVoice;
    internal bool SelfMuted, SelfDeafened;
    internal long LastVoiceAt;
    // Our own statement as last sent to everyone and when, which the short ones in between refer to (ChatNode.VoiceBeat.cs).
    internal volatile StoredVoice? OwnVoice;
    internal long OwnVoiceAt;
    // For each person the time of the newest short statement taken from them, and when we last asked for their full one. Under IndirectGate.
    internal readonly Dictionary<PeerId, (long Beat, long AskedAt)> VoiceBeats = new();
    // Who is known to have each thing that is passed on (what kind, whose, as of when), so it is not sent to someone who already has it.
    internal readonly Dictionary<(string Kind, string From), (long Ts, HashSet<string> Who)> Holders = new();
    internal readonly object IndirectGate = new();
    internal readonly Dictionary<string, StoredSound> SoundEntries = new();
    internal readonly object SoundGate = new();
    internal StoredPlaylist? PlaylistState;
    internal readonly object PlaylistGate = new();
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<string>> PlaylistAnswers = new();
    internal volatile string? HostedServerId;
    internal readonly Dictionary<string, StoredGif> GifEntries = new();
    internal readonly object GifGate = new();
    internal readonly Dictionary<string, StoredPin> PinEntries = new();
    internal readonly object PinGate = new();
    internal readonly Dictionary<string, StoredRole> RoleEntries = new();
    internal readonly object RoleGate = new();
    internal readonly Dictionary<string, StoredMod> ModEntries = new();
    internal readonly object ModGate = new();
    /// <summary>Orders from someone who, as far as this device knows, may not give them: kept in memory in case the news that they are an admin is still on its way. Under <see cref="ModGate"/>.</summary>
    internal readonly List<HeldOrder> HeldMods = new();
    internal int ModVersion;
    internal ModView? ModCache;
    internal int ModCacheVersion = -1;
    internal readonly Dictionary<string, StoredChannel> ChannelEntries = new();
    internal readonly object ChannelGate = new();
    internal int ChannelVersion;
    internal IReadOnlyList<ChannelInfo>? ChannelCache;
    internal int ChannelCacheVersion = -1;
    internal long LastSoundFetchAt;
    internal long LastPresenceAt, LastShuffleAt;

    internal readonly ConcurrentDictionary<PeerId, long> TypingUntil = new();

    /// <summary>Members who are typing now, as far as their direct neighbours of ours have said (see <see cref="ChatNode.TypingIndicators"/>). Empty when the setting is off or the room is too big.</summary>
    public IReadOnlyCollection<PeerInfo> Typing
    {
        get
        {
            long now = Environment.TickCount64;
            return MemberStates.Values.Where(s => TypingUntil.TryGetValue(s.Id, out var until) && until > now).Select(s => s.Info).ToList();
        }
    }

    /// <summary>Someone started or stopped typing; read <see cref="Typing"/> again.</summary>
    public event Action? TypingChanged;
    internal void RaiseTypingChanged() => TypingChanged?.Invoke();

    /// <summary>Tells the members we are directly connected to that we are typing. Call it as keys are pressed: it sends at most once every few seconds, and nothing when the setting is off or the room has too many members.</summary>
    public void SendTyping() => _node.SendTypingToRoom(this);

    public IReadOnlyCollection<PeerInfo> Members =>
        MemberStates.Values.Select(s => s.Info).Concat(Indirect.Values).ToList();

    public event Action<ChatMessage>? MessageReceived;

    /// <summary>Raised when someone joins or leaves the voice channel or mutes or unmutes themselves.</summary>
    public event Action? VoiceChanged;
    internal void RaiseVoiceChanged() => VoiceChanged?.Invoke();

    /// <summary>Who is in the voice channel you are in and whom you cannot reach right now (nobody, when you are not in voice).</summary>
    public VoiceReach VoiceReach => _node.GetVoiceReach(this);

    /// <summary>The call another of your devices holds in this room (a phone can show the one the computer is in), or null. Raises <see cref="OtherDeviceCallChanged"/> when it, or who is speaking in it, changes.</summary>
    public OtherDeviceCall? OtherDeviceCall => _node.GetOtherDeviceCall(this);

    /// <summary>Who the device that holds your call says is speaking in it, as device ids, while <see cref="WatchOtherDeviceCall"/> is on. Only devices of this version or newer say.</summary>
    public IReadOnlyList<PeerId> OtherDeviceSpeaking => _node.OtherDeviceSpeaking(this);

    /// <summary>Starts or stops asking your other devices for who is speaking in the call they hold. Turn it on while a screen shows that call and off when it closes.</summary>
    public void WatchOtherDeviceCall(bool on) => _node.WatchOtherDeviceCall(this, on);

    /// <summary>
    /// Mutes, deafens or takes out of voice the call another of your devices holds in this room (a phone orders the computer). <paramref name="value"/> is the new state
    /// for <see cref="CallCommand.Mute"/> and <see cref="CallCommand.Deafen"/>. Not kept to be sent later: with the other device out of reach it ends at once with
    /// <see cref="CallControlResult.Unreachable"/>. What the call looks like afterwards arrives as the usual <see cref="VoiceChanged"/>.
    /// </summary>
    public Task<CallControlResult> ControlOtherDeviceCallAsync(CallCommand command, bool value = true, CancellationToken cancel = default) =>
        _node.ControlOtherDeviceCallAsync(this, command, value, cancel);

    /// <summary>
    /// Holds push-to-talk on the call another of your devices holds, until the returned <see cref="RemoteTalk"/> is disposed (a button held down on a phone). Only does anything while
    /// that device is set to push-to-talk (<see cref="OtherDeviceCall.PushToTalk"/>); otherwise <see cref="RemoteTalk.Ended"/> says so.
    /// </summary>
    public RemoteTalk HoldToTalkOnOtherDevice() => _node.HoldToTalkOnOtherDevice(this);

    /// <summary>Sets how loud <paramref name="person"/> (a device in the call) is made for the device that holds your call, 0 to 200 percent.</summary>
    public Task<CallControlResult> SetOtherDeviceVolumeAsync(PeerId person, int percent, CancellationToken cancel = default) =>
        _node.ControlOtherDeviceCallAsync(this, "volume", null, person.Value, Math.Clamp(percent, 0, 200), cancel);

    /// <summary>Silences <paramref name="person"/> for the device that holds your call (without telling them), or stops silencing them.</summary>
    public Task<CallControlResult> MuteOnOtherDeviceAsync(PeerId person, bool muted, CancellationToken cancel = default) =>
        _node.ControlOtherDeviceCallAsync(this, "localmute", muted, person.Value, null, cancel);

    /// <summary>Plays a sound of the room's soundboard (see <see cref="Sounds"/>) in the call the device that holds it is in.</summary>
    public Task<CallControlResult> PlaySoundOnOtherDeviceAsync(string soundId, CancellationToken cancel = default) =>
        _node.ControlOtherDeviceCallAsync(this, "sound", null, soundId, null, cancel);

    /// <summary>Moves the call another of your devices holds to another voice channel of this room (the device joins it with its own audio).</summary>
    public Task<CallControlResult> SwitchOtherDeviceChannelAsync(string channelId, CancellationToken cancel = default) =>
        _node.ControlOtherDeviceCallAsync(this, "channel", null, channelId, null, cancel);

    /// <summary>How the device that holds your call has set people apart from the default (its last word, while <see cref="WatchOtherDeviceCall"/> is on): who is louder, quieter or silenced for it.</summary>
    public IReadOnlyDictionary<PeerId, PersonMix> OtherDeviceMix => _node.OtherDeviceMix(this);

    /// <summary>Another of your devices set how loud a person is, or silenced them, for the call this device is in: the app puts its own controls in line (read <see cref="Yaparr.Voice.VoiceSession.GetVolume"/>).</summary>
    public event Action<PeerId>? VoiceMixChanged;
    internal void RaiseVoiceMixChanged(PeerId person) => VoiceMixChanged?.Invoke(person);

    /// <summary>
    /// Another of your devices asked for the call this device is in to move to another voice channel. The app joins it (<see cref="JoinVoice(string)"/> with its own audio set up),
    /// since only it has the microphone and speakers; with no one listening the order is answered as not understood.
    /// </summary>
    public event Action<PeerId, string>? VoiceSwitchRequested;
    internal bool RaiseVoiceSwitchRequested(PeerId device, string channel)
    {
        var handlers = VoiceSwitchRequested;
        if (handlers == null) return false;
        handlers(device, channel);
        return true;
    }

    /// <summary>Another of your devices ordered the call this device is in (mute, deafen or leave) and it was done: the app puts its own buttons in line. For a leave the session has already ended.</summary>
    public event Action<PeerId, CallCommand>? VoiceControlled;
    internal void RaiseVoiceControlled(PeerId device, CallCommand command) => VoiceControlled?.Invoke(device, command);

    public event Action? OtherDeviceCallChanged;
    internal void RaiseOtherDeviceCallChanged() => OtherDeviceCallChanged?.Invoke();
    internal long LastFeedAt, LastWatchAt;
    internal string LastOtherDeviceCall = "";

    /// <summary>You joined voice in this room on another of your devices, so this device left it.</summary>
    public event Action<PeerId>? VoiceTakenOver;
    internal void RaiseVoiceTakenOver(PeerId device) => VoiceTakenOver?.Invoke(device);

    /// <summary>The streams shared with this room right now (a screen, for example), as last announced.</summary>
    public IReadOnlyList<MediaGroupInfo> MediaGroups =>
        Media.Values.Where(g => g.Kind != "voice").Select(g => g.Info).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Where this node stands in the room's voice tree, if the channel is big enough to have one.</summary>
    public MediaStatus? VoiceTreeStatus =>
        Media.Values.FirstOrDefault(g => g.Kind == "voice" && g.Joined) is { } g ? _node.StatusOf(g) : null;

    /// <summary>A stream was shared or ended.</summary>
    public event Action? MediaGroupsChanged;
    internal void RaiseMediaChanged() => MediaGroupsChanged?.Invoke();

    /// <summary>The account that owns the room, named in its invite; null for a room made by an earlier version, which has no admins.</summary>
    public PeerId? Owner => _secret.Owner;

    /// <summary>What you are in this room.</summary>
    public RoomRole MyRole => _node.RoleIn(this, _node.AccountId);

    /// <summary>What a person (by account, see <see cref="PeerInfo.Account"/>) is in this room.</summary>
    public RoomRole RoleOf(PeerId account) => _node.RoleIn(this, account);

    /// <summary>
    /// Whether <paramref name="message"/> names <paramref name="account"/>: by name, or with @everyone when the one who wrote it is
    /// an admin or the owner of this room (from a member, @everyone is only words).
    /// </summary>
    public bool Names(ChatMessage message, PeerId account)
    {
        var named = message.Parts.Mentions;
        return named.Any(m => m.Account == account) || (named.Any(m => m.IsEveryone) && RoleOf(message.From.Account) >= RoomRole.Admin);
    }

    /// <summary>The admins the owner has appointed, not counting the owner.</summary>
    public IReadOnlyList<PeerId> Admins => _node.GetAdmins(this);

    /// <summary>Appoints or removes an admin. Only the owner can; everyone in the room sees it.</summary>
    public void SetAdmin(PeerId account, bool admin) => _node.SetAdmin(this, account, admin);

    /// <summary>The people this room's admins have banned, as far as this device knows. Empty for a room with no owner.</summary>
    public IReadOnlyList<BannedPerson> Banned => _node.GetBanned(this);

    /// <summary>Whether this account is banned from the room.</summary>
    public bool IsBanned(PeerId account) => _node.IsBannedIn(this, account);

    /// <summary>
    /// Bans an account from the room (owner or admin only; an admin cannot ban another admin or the owner). Every member's app
    /// then ignores the person: their messages are hidden, they leave the member list and voice, and nothing is sent to them.
    /// This does not take the room key away from them; it holds until they come back under another identity.
    /// </summary>
    public void Ban(PeerId account, string name) => _node.Ban(this, account, name);

    /// <summary>Lifts a ban.</summary>
    public void Unban(PeerId account) => _node.Unban(this, account);

    /// <summary>
    /// The owner (only) takes an account out of the room without banning it: it leaves everyone's list of people, and its app leaves the room if it is on, and
    /// is told so (<see cref="RemovedFromRoom"/>). Nothing keeps the person out: they come back by opening the invite again, which is the difference from
    /// <see cref="Ban"/>. Throws <see cref="InvalidOperationException"/> for anyone who is not the owner, for yourself, and in a room with no owner.
    /// </summary>
    public void RemoveFromRoom(PeerId account, string name) => _node.RemoveFromRoom(this, account, name);

    /// <summary>
    /// The owner (only) kicks an account out of the voice channel without banning it: its app leaves the call and everyone else stops listing it there
    /// (<see cref="VoiceKicked"/> tells it). It can join again whenever it likes. Throws <see cref="InvalidOperationException"/> for anyone who is not the
    /// owner, for yourself, when the person is not in voice, and in a room with no owner.
    /// </summary>
    public void KickFromVoice(PeerId account) => _node.KickFromVoice(this, account);

    /// <summary>
    /// The owner removed you from the room (<see cref="RemoveFromRoom"/>) while you were on: leave it, and say so. Only an order that is news raises it; one
    /// from before this room was opened here, or an old one, does not. Raised on another thread.
    /// </summary>
    public event Action? RemovedFromRoom;
    internal void RaiseRemovedFromRoom() => RemovedFromRoom?.Invoke();

    /// <summary>The owner kicked you from voice (<see cref="KickFromVoice"/>): your call here has ended. Raised on another thread.</summary>
    public event Action? VoiceKicked;
    internal void RaiseVoiceKicked() => VoiceKicked?.Invoke();

    // When this room was opened here (unix time), and the newest orders about this account that have been acted on, so that none is acted on twice.
    internal readonly long CreatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal long RemovalHandled, KickHandled;

    /// <summary>Someone changed the words of a message (its key, <see cref="ChatMessage.Key"/>), or it arrived with the history: read it again (<see cref="GetHistory"/> returns the new words, marked <see cref="ChatMessage.Edited"/>).</summary>
    public event Action<string>? MessageEdited;
    internal void RaiseEdited(string key) => MessageEdited?.Invoke(key);

    /// <summary>One message by its <see cref="ChatMessage.Key"/> with the words as edited, or null when it is not held or not shown.</summary>
    public ChatMessage? GetMessage(string messageKey) => _node.GetMessage(this, messageKey);

    /// <summary>
    /// Changes the words of a message you wrote (by its <see cref="ChatMessage.Key"/>; any of your devices may). The old message stays where it is, so replies and
    /// reactions stay on it, and the room shows the new words marked as edited. This is best effort: a member who was offline, or who keeps what they saw, may still hold the old
    /// words, and the app should say so. Only plain words can be changed, not a picture, file or poll. Returns the id of the edit.
    /// </summary>
    public Task<string> EditMessage(string messageKey, string newText, string? channelId = null) => Task.FromResult(_node.EditMessage(this, messageKey, newText, channelId));

    /// <summary>Deletes a message for everyone in the room (the owner and admins delete any message, everyone else their own).</summary>
    public void DeleteMessage(ChatMessage message) => _node.DeleteMessage(this, message);

    /// <summary>Deletes a message for everyone in the room by its <see cref="ChatMessage.Key"/> (the owner and admins any message, everyone else their own), for a message the caller sent a moment ago and holds only as that key.</summary>
    public void DeleteMessage(string key) => _node.DeleteMessage(this, key);

    /// <summary>Removes a sound from the soundboard, whoever added it (owner or admin only).</summary>
    public void DeleteSound(string id) => _node.DeleteSound(this, id);

    /// <summary>A ban, an unban, or a deleted message or sound changed what the room shows. Read <see cref="GetHistory"/> and the member lists again.</summary>
    public event Action? ModerationChanged;
    internal void RaiseModerationChanged() => ModerationChanged?.Invoke();

    /// <summary>
    /// The room's text and voice channels, in order. Every room has the first text channel (<see cref="RoomChannels.DefaultText"/>) and the
    /// first voice channel (<see cref="RoomChannels.DefaultVoice"/>). Everyone can use every channel; only the owner and admins change the list.
    /// </summary>
    public IReadOnlyList<ChannelInfo> Channels => _node.GetChannels(this);

    /// <summary>Adds a channel (owner or admin only).</summary>
    public ChannelInfo CreateChannel(string name, ChannelKind kind, string category = "") => _node.CreateChannel(this, name, kind, category);

    /// <summary>The names of the room's categories (groups of channels), in the order they are shown.</summary>
    public IReadOnlyList<string> Categories => _node.GetCategories(this);

    /// <summary>Puts a channel in a category, made if it is new, or out of any with an empty name (owner or admin only). The first text and voice channels stay outside any.</summary>
    public void SetChannelCategory(string id, string? category) => _node.SetChannelCategory(this, id, category);

    /// <summary>Renames a category (owner or admin only).</summary>
    public void RenameCategory(string name, string newName) => _node.RenameCategory(this, name, newName);

    /// <summary>Takes a category away, leaving its channels outside any category (owner or admin only).</summary>
    public void DeleteCategory(string name) => _node.DeleteCategory(this, name);

    /// <summary>Moves a category up or down among the categories (owner or admin only). Does nothing when it is already at that end.</summary>
    public void MoveCategory(string name, bool up) => _node.MoveCategory(this, name, up);

    /// <summary>Renames a channel, the first text and voice channels included (owner or admin only).</summary>
    public void RenameChannel(string id, string name) => _node.RenameChannel(this, id, name);

    /// <summary>Removes a channel (owner or admin only); the first text and voice channels cannot be removed. Its messages stay in the history but are no longer shown.</summary>
    public void DeleteChannel(string id) => _node.DeleteChannel(this, id);

    /// <summary>
    /// Moves a channel up or down among the channels of its kind (owner or admin only). The first text channel and the first voice
    /// channel cannot be moved and stay first. Does nothing when the channel is already at that end.
    /// </summary>
    public void MoveChannel(string id, bool up) => _node.MoveChannel(this, id, up);

    /// <summary>A channel was added, renamed, moved or removed.</summary>
    public event Action? ChannelsChanged;

    internal void RaiseChannelsChanged()
    {
        // The voice session ends first, so that anyone who hears of the change finds you already out of the channel.
        _node.LeaveRemovedVoiceChannel(this);
        ChannelsChanged?.Invoke();
    }

    /// <summary>The voice channel you were in was removed, and you were taken out of it. The argument is the channel's id.</summary>
    public event Action<string>? VoiceChannelRemoved;
    internal void RaiseVoiceChannelRemoved(string channelId) => VoiceChannelRemoved?.Invoke(channelId);

    /// <summary>The owner appointed or removed an admin.</summary>
    public event Action? RolesChanged;
    internal void RaiseRolesChanged() => RolesChanged?.Invoke();

    /// <summary>The room's soundboard, by name. Anyone in the room can add sounds; only the person who added one can change or remove it.</summary>
    public IReadOnlyList<SoundInfo> Sounds => _node.GetSounds(this);

    /// <summary>A sound was added, changed, removed or finished downloading.</summary>
    public event Action? SoundsChanged;
    internal void RaiseSoundsChanged() => SoundsChanged?.Invoke();

    /// <summary>The room's GIF shelf: pictures any member added, newest first. Anyone in the room can add one; only the person who added one can remove it, and an admin can take any down.</summary>
    public IReadOnlyList<GifInfo> Gifs => _node.GetGifs(this);

    /// <summary>A picture was added to or removed from the shelf, or finished downloading.</summary>
    public event Action? GifsChanged;
    internal void RaiseGifsChanged() => GifsChanged?.Invoke();

    /// <summary>Adds a picture to the room's GIF shelf (PNG, JPEG, GIF or WebP up to <see cref="GifLimits.MaxBytes"/>).</summary>
    public GifInfo AddGif(byte[] data) => _node.AddGif(this, data);

    /// <summary>
    /// The room's custom emoji, by name: pictures any member added to be written as <c>:name:</c> (see <see cref="CustomEmoji"/>). They are kept with the shelf
    /// (the same signed list, removals and take-downs: <see cref="RemoveGif"/> and <see cref="DeleteGif"/> work on their ids), but are not pictures to send.
    /// </summary>
    public IReadOnlyList<GifInfo> Emoji => _node.GetEmoji(this);

    /// <summary>Adds a custom emoji to the room under a name. Throws <see cref="ArgumentException"/>, with a message for the person, for a name or picture that cannot be used or a name that is taken.</summary>
    public GifInfo AddEmoji(string name, byte[] data) => _node.AddEmoji(this, name, data);

    /// <summary>Removes a picture you added.</summary>
    public void RemoveGif(string id) => _node.RemoveGif(this, id);

    /// <summary>Takes a picture off the shelf for everyone. Only for the owner and admins of the room.</summary>
    public void DeleteGif(string id) => _node.DeleteGif(this, id);

    /// <summary>The picture's file, if it is on this computer.</summary>
    public byte[]? GetGif(string id) => _node.ReadGif(this, id);

    /// <summary>Starts downloading the shelf's pictures that are not here yet; <see cref="GifsChanged"/> is raised as each arrives. Call it when the shelf is opened.</summary>
    public void RequestGifs() => _node.RequestGifs(this);

    /// <summary>
    /// The room's pinned messages, newest pin first (<see cref="PinnedMessage"/>): any member can pin a message in a channel (<see cref="PinMessage"/>), up to
    /// <see cref="PinLimits.PerChannel"/> in a channel. The pin keeps a copy of the message's words, so it still shows when the message is no longer on show.
    /// </summary>
    public IReadOnlyList<PinnedMessage> PinnedMessages => _node.GetPins(this, null);

    /// <summary>The pinned messages of one text channel, newest pin first.</summary>
    public IReadOnlyList<PinnedMessage> GetPinnedMessages(string channelId) => _node.GetPins(this, channelId);

    /// <summary>A message was pinned or unpinned.</summary>
    public event Action? PinsChanged;
    internal void RaisePinsChanged() => PinsChanged?.Invoke();

    /// <summary>Pins a message of this room. Any member can. Nothing happens if it is pinned already. Throws <see cref="InvalidOperationException"/>, with a message for the person, when the channel has as many pins as it can hold.</summary>
    public PinnedMessage PinMessage(ChatMessage message) => _node.PinMessage(this, message);

    /// <summary>Takes a pin down. Whoever pinned the message can; the owner and admins can take down any pin (a signed order, like taking down a picture).</summary>
    public void UnpinMessage(string pinId) => _node.UnpinMessage(this, pinId);

    // ---- the watch playlist (see ChatNode.Playlist) ----

    /// <summary>The room's watch playlist: what is to be played next when someone streams a film into the room, in order, kept for the next stream.</summary>
    public PlaylistSnapshot Playlist => _node.GetPlaylist(this);

    /// <summary>The playlist changed (by you, or heard from the one who is streaming). Raised on another thread.</summary>
    public event Action? PlaylistChanged;
    internal void RaisePlaylistChanged() => PlaylistChanged?.Invoke();

    /// <summary>Whether this device is streaming into the room and so keeps the playlist.</summary>
    public bool HostsPlaylist => HostedServerId != null;

    /// <summary>This device starts streaming from the Jellyfin server <paramref name="serverId"/> and keeps the playlist (others may not add until it is allowed).</summary>
    public void StartHostingPlaylist(string serverId) => _node.StartHostingPlaylist(this, serverId);

    /// <summary>The streaming ended: the playlist stays as it is, for the next stream.</summary>
    public void StopHostingPlaylist() => _node.StopHostingPlaylist(this);

    /// <summary>Adds something to the end (only the streamer).</summary>
    public PlaylistItem AddToPlaylist(PlaylistDraft draft) => _node.AddToPlaylist(this, draft);

    /// <summary>Removes any item (only the streamer).</summary>
    public void RemoveFromPlaylist(string entryId) => _node.RemoveFromPlaylist(this, entryId);

    /// <summary>Moves an item one place up or down (only the streamer).</summary>
    public void MoveInPlaylist(string entryId, bool up) => _node.MoveInPlaylist(this, entryId, up);

    /// <summary>Takes everything off the playlist (only the streamer).</summary>
    public void ClearPlaylist() => _node.ClearPlaylist(this);

    /// <summary>Whether others may add to the playlist and browse the streamer's library to do it (only the streamer).</summary>
    public void SetOthersMayAddToPlaylist(bool allowed) => _node.SetOthersMayAdd(this, allowed);

    /// <summary>Asks the streamer to add something (they must allow it). <paramref name="host"/> is the device that streams.</summary>
    public void AskToAdd(PeerId host, PlaylistDraft draft) => _node.AskPlaylistAdd(this, host, draft);

    /// <summary>Asks the streamer to remove something this person added.</summary>
    public void AskToRemove(PeerId host, string entryId) => _node.AskPlaylistRemove(this, host, entryId);

    /// <summary>Asks the streamer's app a question about their library (the answer is what their app sends back). Fails after a while when nothing answers.</summary>
    public Task<string> AskLibraryAsync(PeerId host, string question, CancellationToken ct = default) => _node.BrowsePlaylistAsync(this, host, question, ct);

    /// <summary>Someone who may add to the playlist asks about the library you stream from (only while you stream). Answer it with <see cref="PlaylistBrowseRequest.Respond"/>. Raised on another thread.</summary>
    public event Action<PlaylistBrowseRequest>? PlaylistBrowseRequested;
    internal void RaisePlaylistBrowse(PlaylistBrowseRequest request) => PlaylistBrowseRequested?.Invoke(request);

    /// <summary>A sound is being played into the voice channel you are in (possibly by you).</summary>
    public event Action<PeerId, SoundInfo>? SoundPlayed;
    internal void RaiseSoundPlayed(PeerId by, SoundInfo sound) => SoundPlayed?.Invoke(by, sound);

    /// <summary>Adds a sound to the soundboard (see <see cref="SoundClip.FromPcm"/> and <see cref="SoundClip.FromWav"/>).</summary>
    public SoundInfo AddSound(string name, SoundClip clip) => _node.AddSound(this, name, clip);

    /// <summary>Renames a sound you added; the owner and the admins of the room can rename any.</summary>
    public void RenameSound(string id, string name) => _node.RenameSound(this, id, name);

    /// <summary>Removes a sound you added.</summary>
    public void RemoveSound(string id) => _node.RemoveSound(this, id);

    /// <summary>The sound itself, if it is on this computer, for previewing.</summary>
    public SoundClip? GetSound(string id) => _node.ReadSound(this, id);

    /// <summary>Plays a sound into the voice channel. False if you are not in voice, have deafened yourself, or do not have the sound yet.</summary>
    public bool PlaySound(string id) => _node.PlaySound(this, id);

    /// <summary>The people currently in this room's voice channel, including you if you have joined.</summary>
    public IReadOnlyList<VoiceParticipant> VoiceParticipants => _node.GetVoiceParticipants(this);

    /// <summary>
    /// The voice channel a screen share from this device goes to: the one you are in, or else the one another of your linked devices is in
    /// (you can share from a device that is not in the call while another of yours is). Null when none of your devices is in voice, and then
    /// there is nothing to share into.
    /// </summary>
    public string? ScreenShareChannel => ActiveVoice?.ChannelId ?? _node.ChannelOfMyOtherDevice(this);

    /// <summary>Whether this device may share its screen with the room now: one of your devices, this one or a linked one, is in a voice channel.</summary>
    public bool CanShareScreen => ScreenShareChannel != null;

    /// <summary>Your session in this room's voice channel, or null if you have not joined.</summary>
    public Yaparr.Voice.VoiceSession? CurrentVoice => ActiveVoice;

    /// <summary>Joins the voice channel. Dispose or Leave the returned session to leave.</summary>
    public Yaparr.Voice.VoiceSession JoinVoice() => _node.JoinVoice(this, RoomChannels.DefaultVoice);

    /// <summary>Joins a voice channel (see <see cref="Channels"/>), leaving the one you are in. Everyone in a room can use every channel.</summary>
    public Yaparr.Voice.VoiceSession JoinVoice(string channelId) => _node.JoinVoice(this, channelId);
    public event Action<PeerInfo>? MemberJoined;
    public event Action<PeerInfo>? MemberLeft;

    /// <summary>A member of this room changed their display name.</summary>
    public event Action<PeerInfo>? MemberRenamed;
    public event Action<DeliveryStatus>? DeliveryChanged;

    /// <summary>Sends a message and returns its id, which <see cref="DeliveryChanged"/> reports on.</summary>
    public Task<string> SendAsync(string text) => Task.FromResult(_node.SendRoomMessage(this, text, null));

    /// <summary>The reactions on a message changed (the key of the message, <see cref="ChatMessage.Key"/>): someone put an emoji on it, took one off, or one arrived with the history.</summary>
    public event Action<string>? ReactionsChanged;

    /// <summary>The reactions on the messages of this room, counted from its history now (people you blocked or the room banned do not count).</summary>
    public ReactionSet GetReactions() => _node.GetReactions(this);

    /// <summary>Which of the messages with these keys (<see cref="ChatMessage.Key"/>) are still to be shown: held, and not deleted or from someone blocked or banned.</summary>
    public ISet<string> WhichAreShown(IReadOnlyCollection<string> messageKeys) => _node.WhichAreShown(this, messageKeys);

    /// <summary>The reactions on the messages with these keys (<see cref="ChatMessage.Key"/>), counted from the history now.</summary>
    public ReactionSet GetReactions(IReadOnlyCollection<string> messageKeys) => _node.GetReactions(this, messageKeys);

    /// <summary>
    /// Puts <paramref name="emoji"/> (one of <see cref="EmojiData"/>) on the message with the key <paramref name="messageKey"/>, or takes it off again
    /// (<paramref name="on"/> false). It is sent as a message of its own, in <paramref name="channelId"/> (the channel of the message it is on), and
    /// is not shown as one. Returns its id.
    /// </summary>
    public Task<string> SendReactionAsync(string messageKey, string emoji, bool on, string? channelId = null)
    {
        var id = _node.SendRoomMessage(this, MessageEnvelope.WrapReaction(messageKey, emoji, on, _node.LinkedDeviceKey, _node.LinkedDeviceCertificate), channelId);
        ReactionsChanged?.Invoke(messageKey);
        return Task.FromResult(id);
    }

    /// <summary>
    /// Puts a custom emoji (a room's or your own, see <see cref="ChatNode.PrepareEmoji"/>) on the message with the key <paramref name="messageKey"/>, or takes it off again.
    /// The reaction carries the emoji's description, so everyone can fetch its picture from you or from whoever has it.
    /// </summary>
    public Task<string> SendReactionAsync(string messageKey, CustomEmoji custom, bool on, string? channelId = null)
    {
        var id = _node.SendRoomMessage(this, MessageEnvelope.WrapReaction(messageKey, "", on, _node.LinkedDeviceKey, _node.LinkedDeviceCertificate, custom), channelId);
        ReactionsChanged?.Invoke(messageKey);
        return Task.FromResult(id);
    }

    /// <summary>Who a message you sent has reached, while it is still being tracked.</summary>
    public IReadOnlyList<DeliveryRecipient> GetDeliveryDetails(string messageId) => _node.GetDeliveryDetails(messageId);

    /// <summary>Sends a message to a text channel (see <see cref="Channels"/>) and returns its id.</summary>
    public Task<string> SendAsync(string text, string channelId) => Task.FromResult(_node.SendRoomMessage(this, text, channelId));

    /// <summary>
    /// Sends a message that answers the message with the key <paramref name="replyTo"/> (<see cref="ChatMessage.Key"/>) and names
    /// <paramref name="mentions"/> (accounts, up to <see cref="MessageEnvelope.MaxMentions"/>); the words themselves should say
    /// who is named: each <see cref="Mention"/> says whom, and the name as it is written after an @ in the words. Either can be left out. Returns the id of the message.
    /// </summary>
    public Task<string> SendAsync(string text, string? channelId, string? replyTo, IReadOnlyCollection<Mention>? mentions = null, LinkPreview? preview = null, IReadOnlyCollection<CustomEmoji>? emoji = null, TimeSpan? disappearAfter = null) =>
        Task.FromResult(_node.SendRoomMessage(this, MessageEnvelope.Wrap(text, replyTo, mentions, preview, emoji, disappearAfter: disappearAfter), channelId));

    /// <summary>
    /// Asks the members you are connected to for messages you do not have, by key (<see cref="ChatMessage.Key"/>), for example the
    /// message a reply answers that has dropped out of your history. What they still hold arrives through
    /// <see cref="MessageReceived"/> (marked <see cref="ChatMessage.IsCatchUp"/>); what nobody holds never comes. Returns how many
    /// members were asked. At most <see cref="ChatNode.MaxWanted"/> keys are asked for at once.
    /// </summary>
    public int RequestMessages(IEnumerable<string> keys) => _node.RequestMessages(this, keys);

    /// <summary>Sends an unconfirmed message again to the members who have not confirmed it.</summary>
    public void Retry(string messageId) => _node.RetryMessage(messageId);

    public Task LeaveAsync() => _node.LeaveRoomAsync(this);

    /// <summary>
    /// Starts an activity of a plugin (<see cref="ChatNode.Plugins"/>), such as a game of chess, and returns the key of its message (<see cref="ChatMessage.Key"/>), which the moves and
    /// <see cref="GetActivity"/> name. <paramref name="init"/> is what the plugin needs to begin, or empty. Everyone who has the plugin plays it from the moves; everyone else sees the words.
    /// </summary>
    public Task<string> StartActivityAsync(string plugin, string init = "", string? channelId = null) => Task.FromResult(_node.StartActivity(this, plugin, init, channelId));

    /// <summary>The newest activity of a plugin in a channel (the main one when null), or null when there is none: the one to go to instead of starting another.</summary>
    public ActivityRef? FindActivity(string plugin, string? channelId = null) => _node.FindActivity(this, plugin, channelId);

    /// <summary>
    /// There is one activity of a plugin to a channel: when one is there and not over this gives its key and false; otherwise it starts a new one (see <see cref="StartActivityAsync"/>)
    /// and gives its key and true. (Two people starting at the same moment can still end up with two.)
    /// </summary>
    public async Task<(string Key, bool IsNew)> OpenActivityAsync(string plugin, string init = "", string? channelId = null) =>
        FindActivity(plugin, channelId) is { Over: false } open ? (open.Key, false) : (await StartActivityAsync(plugin, init, channelId), true);

    /// <summary>Makes a move in the activity that the message with this key started. It must be one the plugin accepts from you now, or this throws and nothing is sent.</summary>
    public Task<string> MoveAsync(string activityKey, string move) => Task.FromResult(_node.MakeMove(this, activityKey, move));

    /// <summary>Where an activity has got to (its state, the moves that counted and the key the next move follows), or null when it cannot be played here (not held, or its plugin is not on this device).</summary>
    public ActivityGame? GetActivity(string activityKey) => _node.GetActivity(this, activityKey);

    /// <summary>A room has no one opponent, so no record.</summary>
    public ActivityRecord? GetRecord(string plugin) => null;

    /// <summary>Raised with the key of an activity when a move has been made in it (by anyone, on any device of yours), including moves that arrive with the history.</summary>
    public event Action<string>? ActivityChanged;
    internal void RaiseActivityChanged(string key) => ActivityChanged?.Invoke(key);

    // A reaction arrives as a message but is not shown as one: it changes what the message it is on shows.
    internal void RaiseMessage(ChatMessage m)
    {
        if (m.Parts.Reaction is { } reaction) ReactionsChanged?.Invoke(reaction.Target);
        else if (m.Parts.Edit is { } edited) MessageEdited?.Invoke(edited);
        else if (m.Parts.Move is { } move) ActivityChanged?.Invoke(move.Target);
        else MessageReceived?.Invoke(m);
    }
    internal void RaiseJoined(PeerInfo p) => MemberJoined?.Invoke(p);
    internal void RaiseLeft(PeerInfo p) => MemberLeft?.Invoke(p);
    internal void RaiseRenamed(PeerInfo p) => MemberRenamed?.Invoke(p);
    internal void RaiseDelivery(DeliveryStatus s) => DeliveryChanged?.Invoke(s);
}

public sealed class DirectChat : IActivityHost
{
    private readonly ChatNode _node;

    internal DirectChat(ChatNode node, PeerId peer)
    {
        _node = node;
        PeerId = peer;
    }

    public PeerId PeerId { get; }

    /// <summary>Deletes this chat and its history on every device of your account (see <see cref="ChatNode.DeleteDirectChat"/>). False for the chat with yourself.</summary>
    public bool Delete() => _node.DeleteDirectChat(PeerId);
    /// <summary>Whether this is the chat with yourself (<see cref="ChatNode.NotesChat"/>), where you write notes for your own devices. It cannot be removed.</summary>
    public bool IsNotes => _node.IsNotesChat(PeerId);

    /// <summary>The other person's connected device; none for the chat with yourself, which is not another person.</summary>
    public PeerInfo? Peer => IsNotes ? null : _node.GetPeerInfo(PeerId);

    /// <summary>Whether a message can be handed over now. The chat with yourself always can: a note is kept here and reaches your other devices when they are reachable.</summary>
    public bool IsConnected => IsNotes || Peer != null;

    /// <summary>The name to show: the connected person's, or else the last one they used in this conversation; "Notes to self" for the chat with yourself.</summary>
    public string DisplayName => IsNotes ? ChatNode.NotesName : Peer?.DisplayName ?? _node.DirectNameOf(PeerId) ?? PeerId.Short;

    /// <summary>The newest messages of this conversation (<see cref="ChatNode.InitialHistoryPerChannel"/> of them; those sent and received on any of your devices), oldest first. Everything is kept; earlier ones are read with <see cref="GetEarlierHistory"/>.</summary>
    public IReadOnlyList<ChatMessage> History => _node.GetDirectHistory(PeerId);

    /// <summary>
    /// Earlier messages of this conversation arrived from your other devices or from the other person's, because they were asked for with
    /// <see cref="RequestEarlierHistory"/>. They are kept, not shown as new messages: read them with <see cref="GetEarlierHistory"/>.
    /// </summary>
    public event Action? EarlierHistoryReceived;
    internal void RaiseEarlierHistory() => EarlierHistoryReceived?.Invoke();

    /// <summary>History was taken into the store from the account's kept copy (sync): what is shown should be read again.</summary>
    public event Action? HistoryChanged;
    internal void RaiseHistoryChanged() => HistoryChanged?.Invoke();

    /// <summary>
    /// Asks your other devices and the other person's (those connected, up to four) for the messages before the one with the id <paramref name="beforeId"/>, when this
    /// device holds nothing earlier. Returns how many were asked: 0 when none is connected, history sync is off, or the message is not held.
    /// </summary>
    public int RequestEarlierHistory(string beforeId) => _node.RequestEarlierDirectHistory(PeerId, beforeId);

    /// <summary>
    /// Brings the messages with these keys (<see cref="ChatMessage.Key"/>, what a reply names its original by) to the screen: the ones this device holds but has not shown
    /// are shown at once, and the rest are asked for from your other devices and the person's, and arrive through <see cref="MessageReceived"/>. Returns how many devices
    /// were asked, 0 if none could be, or -1 when everything was held here.
    /// </summary>
    public int RequestMessages(IEnumerable<string> keys) => _node.RequestDirectMessages(PeerId, keys);

    /// <summary>
    /// Brings a message this device holds to the screen by the key a search found it under (<see cref="SearchHit.Key"/>; it is not the key a reply names it by) and returns
    /// the key it goes by on screen, for <see cref="RequestMessages"/> and for finding it in a list. Null when it is not held or is not shown.
    /// </summary>
    public string? ShowHeld(string searchKey) => _node.ShowHeldDirect(PeerId, searchKey);

    /// <summary>The messages before the one with the id <paramref name="beforeId"/> (<see cref="ChatMessage.Id"/>), oldest first, up to <paramref name="count"/> of them.</summary>
    public HistoryPage GetEarlierHistory(string beforeId, int count = 100) => _node.GetEarlierDirectHistory(PeerId, beforeId, Math.Clamp(count, 1, 500));

    /// <summary>
    /// Deletes a note (the message with this <see cref="ChatMessage.Id"/>) for good on every device of your account. Only the chat with yourself has this; other conversations
    /// are the other person's as well. False when this is not that chat or the note is not here.
    /// </summary>
    public bool DeleteNote(string messageId) => IsNotes && _node.DeleteNote(messageId);

    /// <summary>Which of these messages (by id) of the chat with yourself were deleted, here or on another of your devices; read again when <see cref="HistoryChanged"/> is raised.</summary>
    public IReadOnlySet<string> DeletedNotesAmong(IEnumerable<string> messageIds) => IsNotes ? _node.RemovedNotesAmong(messageIds) : new HashSet<string>();

    /// <summary>The time of the newest message from them that you have read, on any of your devices.</summary>
    public DateTimeOffset? ReadUpTo => _node.DirectReadUpTo(PeerId);

    /// <summary>Records that you have read the conversation up to now, so your other devices stop counting it as unread.</summary>
    public void MarkRead() => _node.MarkDirectRead(PeerId);

    /// <summary>Another of your devices read this conversation.</summary>
    public event Action? ReadChanged;

    /// <summary>How far the other person has read this chat: the time of the newest of your messages they read. Null unless both of you have read receipts on (<see cref="ChatNode.ReadReceipts"/>) and they said so.</summary>
    public DateTimeOffset? TheyReadUpTo => _node.TheyReadUpTo(PeerId);

    /// <summary><see cref="TheyReadUpTo"/> changed.</summary>
    public event Action? TheyReadChanged;
    internal void RaiseTheyRead() => TheyReadChanged?.Invoke();

    internal long TypingUntil;

    /// <summary>Whether the other person is typing to you now (see <see cref="ChatNode.TypingIndicators"/>).</summary>
    public bool IsTyping => !IsNotes && Environment.TickCount64 < Volatile.Read(ref TypingUntil);

    /// <summary>The other person started or stopped typing.</summary>
    public event Action? TypingChanged;
    internal void RaiseTypingChanged() => TypingChanged?.Invoke();

    /// <summary>Tells the other person's connected devices that you are typing. Sends at most once every few seconds, and nothing when the setting is off.</summary>
    public void SendTyping() => _node.SendTypingToPerson(PeerId);

    public event Action<ChatMessage>? MessageReceived;
    public event Action<DeliveryStatus>? DeliveryChanged;

    /// <summary>The reactions on a message changed (the key of the message, <see cref="ChatMessage.Key"/>): someone put an emoji on it, took one off, or one arrived with the history.</summary>
    public event Action<string>? ReactionsChanged;

    /// <summary>The reactions on the messages of this conversation, yours and theirs.</summary>
    public ReactionSet GetReactions() => _node.GetDirectReactions(PeerId);

    /// <summary>The reactions on the messages with these keys (<see cref="ChatMessage.Key"/>), yours and theirs.</summary>
    public ReactionSet GetReactions(IReadOnlyCollection<string> messageKeys) => _node.GetDirectReactions(PeerId, messageKeys);

    /// <summary>Puts <paramref name="emoji"/> on the message with the key <paramref name="messageKey"/>, or takes it off again (<paramref name="on"/> false). The emoji has to be one of <see cref="EmojiData"/>.</summary>
    public Task<string> SendReactionAsync(string messageKey, string emoji, bool on)
    {
        var id = _node.SendDirectMessage(PeerId, MessageEnvelope.WrapReaction(messageKey, emoji, on));
        ReactionsChanged?.Invoke(messageKey);
        return Task.FromResult(id);
    }

    /// <summary>Puts a custom emoji (see <see cref="ChatNode.PrepareEmoji"/>) on the message with the key <paramref name="messageKey"/>, or takes it off again.</summary>
    public Task<string> SendReactionAsync(string messageKey, CustomEmoji custom, bool on)
    {
        var id = _node.SendDirectMessage(PeerId, MessageEnvelope.WrapReaction(messageKey, "", on, custom: custom));
        ReactionsChanged?.Invoke(messageKey);
        return Task.FromResult(id);
    }

    public Task<string> SendAsync(string text) => Task.FromResult(_node.SendDirectMessage(PeerId, text));

    /// <summary>Starts an activity of a plugin (a game of chess) with this person, as <see cref="ChatRoom.StartActivityAsync"/> does in a room. Returns the key of its message.</summary>
    public Task<string> StartActivityAsync(string plugin, string init = "") => Task.FromResult(_node.StartDirectActivity(PeerId, plugin, init));

    /// <summary>The newest activity of a plugin in this chat, or null when there is none.</summary>
    public ActivityRef? FindActivity(string plugin) => _node.FindDirectActivity(PeerId, plugin);

    /// <summary>As <see cref="ChatRoom.OpenActivityAsync"/>: one activity of a plugin to a chat, so an unfinished one is gone to, and only otherwise a new one is started.</summary>
    public async Task<(string Key, bool IsNew)> OpenActivityAsync(string plugin, string init = "") =>
        FindActivity(plugin) is { Over: false } open ? (open.Key, false) : (await StartActivityAsync(plugin, init), true);

    /// <summary>Makes a move in an activity of this chat, given the key of the message that started it.</summary>
    public Task<string> MoveAsync(string activityKey, string move) => Task.FromResult(_node.MakeDirectMove(PeerId, activityKey, move));

    /// <summary>Where the activity has got to, or null when this device cannot play it.</summary>
    public ActivityGame? GetActivity(string activityKey) => _node.GetDirectActivity(PeerId, activityKey);

    /// <summary>Your wins, losses and draws against this person in the finished games of a plugin held here, all time (what history was removed, or has not reached this device, is not counted).</summary>
    public ActivityRecord? GetRecord(string plugin) => IsNotes ? null : _node.GetDirectRecord(PeerId, plugin);

    /// <summary>A move was made in an activity of this chat (the key of the message that started it).</summary>
    public event Action<string>? ActivityChanged;
    internal void RaiseActivityChanged(string key) => ActivityChanged?.Invoke(key);

    /// <summary>Someone changed the words of a message (its key on this device, <see cref="ChatMessage.Key"/>): read it again with <see cref="GetMessage"/>.</summary>
    public event Action<string>? MessageEdited;
    internal void RaiseEdited(string key) => MessageEdited?.Invoke(key);

    /// <summary>One message by its <see cref="ChatMessage.Key"/> with the words as edited, or null when it is not held.</summary>
    public ChatMessage? GetMessage(string messageKey) => _node.GetDirectMessage(PeerId, messageKey);

    /// <summary>
    /// Changes the words of a message you wrote in this chat (by its <see cref="ChatMessage.Key"/>; any of your devices may). Best effort, as in a room: the other person may
    /// have, and keep, the old words. Only plain words can be changed. Returns the id of the edit.
    /// </summary>
    public Task<string> EditMessage(string messageKey, string newText) => Task.FromResult(_node.EditDirectMessage(PeerId, messageKey, newText));

    /// <summary>Sends a message that answers the message with the key <paramref name="replyTo"/> (<see cref="ChatMessage.Key"/>).</summary>
    public Task<string> SendAsync(string text, string? replyTo, LinkPreview? preview = null, IReadOnlyCollection<CustomEmoji>? emoji = null, TimeSpan? disappearAfter = null) => Task.FromResult(_node.SendDirectMessage(PeerId, MessageEnvelope.Wrap(text, replyTo, null, preview, emoji, disappearAfter: disappearAfter)));

    /// <summary>Who a message you sent has reached, while it is still being tracked.</summary>
    public IReadOnlyList<DeliveryRecipient> GetDeliveryDetails(string messageId) => _node.GetDeliveryDetails(messageId);

    public void Retry(string messageId) => _node.RetryMessage(messageId);

    // A reaction arrives as a message but is not shown as one: it changes what the message it is on shows.
    internal void RaiseMessage(ChatMessage m)
    {
        if (m.Parts.Reaction is { } reaction) ReactionsChanged?.Invoke(reaction.Target);
        else if (m.Parts.Edit is { } edited) _node.AnnounceDirectEdit(PeerId, edited);
        else if (m.Parts.Move is { } move) _node.AnnounceDirectActivity(PeerId, move.Target);
        else MessageReceived?.Invoke(m);
    }
    internal void RaiseDelivery(DeliveryStatus s) => DeliveryChanged?.Invoke(s);
    internal void RaiseRead() => ReadChanged?.Invoke();
}

/// <summary>How far a room is in getting going on this device (see <see cref="ChatRoom.SyncState"/>).</summary>
public enum RoomSyncState
{
    /// <summary>No one from the room has been reached yet.</summary>
    FindingMembers,

    /// <summary>Connected to members, and the messages missed so far are still arriving.</summary>
    LoadingHistory,

    /// <summary>Connected, and nothing more is arriving.</summary>
    Ready,

    /// <summary>Looked for a while and found no one; the room is quiet, and will connect when someone comes online.</summary>
    NoOneOnline,
}

internal static class RoomSyncTimes
{
    public const long GiveUpFindingMs = 60_000;

    /// <summary>History counts as still arriving until this long after the last request or batch.</summary>
    public const long QuietMs = 3_000;
}
