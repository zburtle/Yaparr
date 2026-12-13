using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>
/// One setting of a person's account, as kept and passed between their devices. Each key holds the latest value;
/// the one with the newer time wins, and a removal is kept as an entry too (with <see cref="Deleted"/> set) so it
/// can overrule an older value on a device that was offline.
/// </summary>
public sealed record AccountEntry(string Key, string? Value, long Ts, bool Deleted = false);

/// <summary>A room one of your devices joined: its key, and the name you gave it.</summary>
public sealed record SyncedRoom(string Name, string Key);

// Your devices keep your name, your blocks and your list of rooms the same. The entries only travel between
// connections whose certificate says they belong to the same account, and they are saved so a device that was
// switched off picks up where it was.
public sealed partial class ChatNode
{
    private const string NameKey = "name", BlockPrefix = "block:", RoomPrefix = "room:", ReadPrefix = "read:";
    private const int MaxEntryKey = 100, MaxEntryValue = 400, EntriesPerMessage = 20;

    private readonly object _acctGate = new();
    private readonly Dictionary<string, AccountEntry> _acct = new();

    private sealed record RoomValue(string N, string K);

    /// <summary>A sibling device added a room (true) or removed one (false). Join or leave it, and remember the change.</summary>
    public event Action<SyncedRoom, bool>? SyncedRoomChanged;

    /// <summary>The name changed because another of your devices renamed you. Remember the new name.</summary>
    public event Action<string>? DisplayNameChanged;

    /// <summary>Raised when the account's name, rooms or blocks change on this device (made here, or heard from another device), so a cloud sync can run soon.</summary>
    public event Action? AccountChanged;

    /// <summary>Everything the account currently holds, for saving or for handing to a device being linked.</summary>
    public IReadOnlyList<AccountEntry> AccountEntries
    {
        get { lock (_acctGate) return _acct.Values.OrderBy(e => e.Key, StringComparer.Ordinal).ToList(); }
    }

    /// <summary>The rooms your account has, according to your devices so far.</summary>
    public IReadOnlyList<SyncedRoom> SyncedRooms
    {
        get { lock (_acctGate) return _acct.Values.Where(e => !e.Deleted && e.Key.StartsWith(RoomPrefix, StringComparison.Ordinal)).Select(ParseRoom).OfType<SyncedRoom>().ToList(); }
    }

    private void LoadAccountState()
    {
        var path = _options.AccountStatePath;
        if (path != null && File.Exists(path))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<AccountEntry[]>(SecretStore.ReadAllBytes(path), Json);
                foreach (var e in saved ?? Array.Empty<AccountEntry>()) if (e != null && IsValidEntry(e)) _acct[e.Key] = e;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                _options.Log?.Invoke($"could not read the saved account settings: {ex.Message}");
            }
        }
        bool seeded = false;
        foreach (var entry in _options.AccountEntries)
            if (IsValidEntry(entry) && Newer(entry, _acct.GetValueOrDefault(entry.Key))) { _acct[entry.Key] = entry; seeded = true; }
        if (seeded) SaveAccountStateLocked();
        // People blocked before this existed: the oldest possible time, so any later unblock on another device overrules it.
        foreach (var blocked in _options.BlockedPeers) _acct.TryAdd(BlockPrefix + blocked.Value, new AccountEntry(BlockPrefix + blocked.Value, "1", 0));
    }

    private void SaveAccountStateLocked()
    {
        var path = _options.AccountStatePath;
        if (path == null) return;
        try
        {
            SecretStore.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(_acct.Values.ToArray(), Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke($"could not save the account settings: {ex.Message}");
        }
    }

    private static bool IsValidEntry(AccountEntry e) =>
        e.Key is { Length: > 0 and <= MaxEntryKey } && (e.Value == null || e.Value.Length <= MaxEntryValue)
        && (e.Key == NameKey || e.Key.StartsWith(BlockPrefix, StringComparison.Ordinal) || e.Key.StartsWith(RoomPrefix, StringComparison.Ordinal)
            || e.Key.StartsWith(ReadPrefix, StringComparison.Ordinal) || e.Key.StartsWith(DmPrefix, StringComparison.Ordinal)
            || e.Key.StartsWith(Dm2Prefix, StringComparison.Ordinal) || e.Key.StartsWith(PinPrefix, StringComparison.Ordinal) || e.Key.StartsWith(SettingPrefix, StringComparison.Ordinal)
            || e.Key.StartsWith(PqSeedPrefix, StringComparison.Ordinal) || e.Key.StartsWith(PqTrustPrefix, StringComparison.Ordinal)
            || e.Key.StartsWith(PqStatePrefix, StringComparison.Ordinal)
            || e.Key.StartsWith(PqComparedPrefix, StringComparison.Ordinal) || e.Key.StartsWith(DeletedChatPrefix, StringComparison.Ordinal));

    /// <summary>True if <paramref name="candidate"/> is the one to keep over <paramref name="current"/> (null: nothing held): the same order every device uses.</summary>
    public static bool IsNewerEntry(AccountEntry candidate, AccountEntry? current) => Newer(candidate, current);

    /// <summary>Whether an entry is one that belongs on the account's cloud copy: the name, rooms, blocks, pins, post-quantum keys, the secrets of direct conversations and which of them were deleted (what is read of a chat stays between the devices).</summary>
    public static bool IsCloudEntry(AccountEntry e) => e.Key == NameKey || e.Key.StartsWith(BlockPrefix, StringComparison.Ordinal) || e.Key.StartsWith(RoomPrefix, StringComparison.Ordinal)
        || e.Key.StartsWith(DmPrefix, StringComparison.Ordinal) || e.Key.StartsWith(Dm2Prefix, StringComparison.Ordinal) || e.Key.StartsWith(PinPrefix, StringComparison.Ordinal) || e.Key.StartsWith(SettingPrefix, StringComparison.Ordinal)
        || e.Key.StartsWith(PqSeedPrefix, StringComparison.Ordinal) || e.Key.StartsWith(PqTrustPrefix, StringComparison.Ordinal)
        || e.Key.StartsWith(PqStatePrefix, StringComparison.Ordinal) || e.Key.StartsWith(PqComparedPrefix, StringComparison.Ordinal)
        || e.Key.StartsWith(DeletedChatPrefix, StringComparison.Ordinal);

    // A total order, so devices that see the same entries in a different order still end up with the same one.
    private static bool Newer(AccountEntry candidate, AccountEntry? current)
    {
        if (current == null) return true;
        if (candidate.Ts != current.Ts) return candidate.Ts > current.Ts;
        if (candidate.Deleted != current.Deleted) return candidate.Deleted;
        return string.CompareOrdinal(candidate.Value, current.Value) > 0;
    }

    private static SyncedRoom? ParseRoom(AccountEntry e)
    {
        try { return JsonSerializer.Deserialize<RoomValue>(e.Value ?? "", Json) is { N.Length: > 0, K.Length: > 0 } v ? new SyncedRoom(v.N, v.K) : null; }
        catch (JsonException) { return null; }
    }

    // Records a change made on this device and tells the other devices.
    private void Stamp(string key, string? value, bool deleted)
    {
        AccountEntry entry;
        lock (_acctGate)
        {
            long ts = NextTimestamp();
            // A change made here is newer than what this device holds for the key, whatever its clock says. A device stamps one more than its last stamp when it writes
            // twice in a millisecond, so its stamps can run ahead of the clock; a change made on another device just after hearing of one of those would otherwise get
            // an older stamp and lose to it, on both devices.
            if (_acct.TryGetValue(key, out var held) && ts <= held.Ts)
            {
                ts = held.Ts + 1;
                long last;
                while ((last = Interlocked.Read(ref _lastTimestamp)) < ts && Interlocked.CompareExchange(ref _lastTimestamp, ts, last) != last) { }
            }
            entry = new AccountEntry(key, value, ts, deleted);
            _acct[key] = entry;
            SaveAccountStateLocked();
        }
        SendToSiblings(new[] { entry });
        AccountChanged?.Invoke();
        if (key.StartsWith(PinPrefix, StringComparison.Ordinal)) PinsChanged?.Invoke();
    }

    private void NoteRoomChanged(ChatRoom room, bool joined)
    {
        var key = RoomPrefix + room.Key;
        var value = JsonSerializer.Serialize(new RoomValue(room.Name, room.SecretText), Json);
        lock (_acctGate)
        {
            // Already recorded that way (a restart joining the saved rooms again, or a room a sibling just added).
            if (_acct.TryGetValue(key, out var existing) && existing.Deleted != joined) return;
        }
        Stamp(key, value, deleted: !joined);
        // A room that is left is not kept pinned (it would only be an entry for a room that is gone).
        if (!joined && IsPinId(room.Key)) Unpin(true, room.Key);
    }

    // The room's key was replaced: the account's record of the room takes the new one, so that a device linked or restored later is not given the dead one.
    private void NoteRoomKeyChanged(ChatRoom room)
    {
        var key = RoomPrefix + room.Key;
        lock (_acctGate)
        {
            if (!_acct.TryGetValue(key, out var existing) || existing.Deleted) return;
            // Another of your devices may have recorded it already; an older key never replaces a newer one.
            if (ParseRoom(existing) is { } known && EpochOfInvite(known.Key) >= room.Epoch) return;
        }
        Stamp(key, JsonSerializer.Serialize(new RoomValue(room.Name, room.SecretText), Json), deleted: false);
    }

    private static int EpochOfInvite(string invite)
    {
        try { return RoomKey.Parse(invite).Epoch; }
        catch (FormatException) { return 0; }
    }

    private void NoteBlockChanged(PeerId person, bool blocked) => Stamp(BlockPrefix + person.Value, "1", deleted: !blocked);

    private bool IsSibling(PeerState peer) => peer.Id != Id && peer.AccountId == AccountId;

    // A device of yours, by its connection's certificate or by what has been learned of it (a presence beacon, the list kept between runs).
    private bool IsOwnDevice(PeerState peer) => IsSibling(peer) || IsMyDevice(peer.Id);

    private void SendToSiblings(IReadOnlyList<AccountEntry> entries)
    {
        if (entries.Count == 0) return;
        foreach (var sibling in _peers.Values.Where(IsSibling)) SendEntries(sibling, entries);
    }

    private void SendEntries(PeerState sibling, IReadOnlyList<AccountEntry> entries)
    {
        // The post-quantum signing seed and mailbox secrets only go over a connection that is itself post-quantum: recorded otherwise, they could be read later.
        if (!sibling.Connection.IsPostQuantum) entries = entries.Where(e => !e.Key.StartsWith(PqSeedPrefix, StringComparison.Ordinal) && !e.Key.StartsWith(Dm2Prefix, StringComparison.Ordinal)).ToList();
        for (int i = 0; i < entries.Count; i += EntriesPerMessage)
            Send(sibling.Connection, new Wire { Type = Wire.Account, Entries = entries.Skip(i).Take(EntriesPerMessage).ToArray() });
    }

    private void SendAccountState(PeerState sibling) => SendEntries(sibling, AccountEntries);

    private void OnAccountEntries(PeerState peer, AccountEntry[] entries)
    {
        // Only another of your own devices may change your settings; the connection's certificate is what proves it.
        if (!IsSibling(peer)) return;
        // The sender is behind on these, for example after being switched off for a while. Equal entries are not
        // sent back, which is what ends the exchange.
        SendEntries(peer, MergeAccountEntries(entries, out _));
    }

    /// <summary>
    /// Takes entries that came from the account's cloud copy (see <c>AccountCloudSync</c>), which only the person's own devices can write: the newer ones win over what
    /// this device holds, exactly as when another device sends them, and are passed on to the other devices that are online.
    /// </summary>
    public void ApplyCloudEntries(IReadOnlyList<AccountEntry> entries)
    {
        MergeAccountEntries(entries.Where(IsCloudEntry).ToArray(), out var applied);
        SendToSiblings(applied);
    }

    // Keeps the entries that are newer than the held ones and applies them; returns the held ones that are newer than the ones given.
    private List<AccountEntry> MergeAccountEntries(AccountEntry[] entries, out List<AccountEntry> applied)
    {
        applied = new List<AccountEntry>();
        var newerHere = new List<AccountEntry>();
        lock (_acctGate)
        {
            foreach (var e in entries.Take(200))
            {
                if (!IsValidEntry(e)) continue;
                var current = _acct.GetValueOrDefault(e.Key);
                if (Newer(e, current)) { _acct[e.Key] = e; applied.Add(e); }
                else if (current != null && Newer(current, e)) newerHere.Add(current);
            }
            if (applied.Count > 0) SaveAccountStateLocked();
        }
        foreach (var e in applied) ApplyEntry(e);
        if (applied.Any(IsCloudEntry)) AccountChanged?.Invoke();
        if (applied.Any(e => e.Key.StartsWith(PinPrefix, StringComparison.Ordinal))) PinsChanged?.Invoke();
        return newerHere;
    }

    private void ApplyEntry(AccountEntry e)
    {
        if (e.Key == NameKey)
        {
            var name = CleanName(e.Value);
            if (e.Deleted || name.Length == 0 || name == _displayName) return;
            ApplyName(name);
            DisplayNameChanged?.Invoke(name);
        }
        else if (e.Key.StartsWith(BlockPrefix, StringComparison.Ordinal))
        {
            var id = e.Key[BlockPrefix.Length..];
            if (!IsValidPeerId(id)) return;
            try { if (e.Deleted) Unblock(new PeerId(id), announce: false); else Block(new PeerId(id), announce: false); }
            catch (ArgumentException) { }
        }
        else if (e.Key.StartsWith(SettingPrefix, StringComparison.Ordinal))
        {
            var setting = e.Key[SettingPrefix.Length..];
            SettingChanged?.Invoke(setting, e.Deleted ? null : e.Value);
            // A status set on another of your devices is yours here too, so the rooms are told at once: a beacon this device sent a moment before the setting arrived
            // is newer than the one the other device sent, and without a fresh one the room shows no status until the next beacon, half a minute later.
            if (setting == ReadReceiptsSetting) ReadReceiptsTurned(!e.Deleted && e.Value == "1");
            if (setting is StatusTextSetting or StatusEmojiSetting or DndSetting)
            {
                foreach (var room in _rooms.Values) SendPresence(room);
                StatusChanged?.Invoke();
            }
        }
        else if (e.Key.StartsWith(DeletedChatPrefix, StringComparison.Ordinal)) ApplyDeletedChatEntry(e);
        else if (e.Key.StartsWith(ReadPrefix, StringComparison.Ordinal))
        {
            var id = e.Key[ReadPrefix.Length..];
            if (IsValidPeerId(id) && _directChats.TryGetValue(new PeerId(id), out var chat))
            {
                chat.RaiseRead();
                SendReadReceipt(chat.PeerId);
            }
        }
        else if (e.Key.StartsWith(RoomPrefix, StringComparison.Ordinal))
        {
            var key = e.Key[RoomPrefix.Length..];
            if (ParseRoom(e) is not { } room) return;
            if (_rooms.ContainsKey(key) == !e.Deleted) return;
            SyncedRoomChanged?.Invoke(room, !e.Deleted);
        }
    }
}
