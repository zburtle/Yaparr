using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Chat;

// Pinned messages in a channel (not to be mixed up with the pinned rooms and chats of ChatNode.Pins.cs). A pin is a signed statement naming the channel and the
// message, with a copy of the message's words, passed around the room like the soundboard and the GIF shelf: any member can pin, the newest statement about a
// pin wins, and a removal is the same pin marked deleted. The device that pinned takes its own pin down that way (the id ties a pin to its device); another device of the same
// account gives an order instead (SignedMod.DeletePin from a member, which counts for their own account's pins only, like a member deleting their own message), and the owner and
// admins take down any pin with the same order, which is then only good while its signer is an admin, as for the pictures of the shelf.
//
// A pin follows its message (#427): it shows the words of an edited message as they are now (WithCurrentWords) and falls back to its own copy when the message is no
// longer held; a deleted message takes its pin with it (PinnedMessageDeleted), and PruneMods keeps the delete order of a pinned message so the pin does not come back.
public sealed partial class ChatNode
{
    private const int PinBatch = 32;

    private static string PinsFile(string directory, ChatRoom room) => Path.Combine(directory, room.Key + ".pins.json");

    // Sealed with the history key when there is one, like the list of sounds: a pin holds the words of a message.
    private void LoadPins(ChatRoom room)
    {
        if (_options.SoundboardDirectory is not { } directory) return;
        try
        {
            var path = PinsFile(directory, room);
            if (!File.Exists(path)) return;
            var bytes = ReadSoundsFile(path, out bool wasPlain);
            if (bytes == null)
            {
                _options.Log?.Invoke("could not open the pinned messages of a room (sealed with another key, or changed); they are kept aside and fetched from the others");
                File.Move(path, path + ".unreadable", overwrite: true);
                return;
            }
            var stored = JsonSerializer.Deserialize<StoredPin[]>(bytes, Json) ?? Array.Empty<StoredPin>();
            lock (room.PinGate)
                foreach (var p in stored.Where(p => p != null && SignedPin.Verify(p, room.Key))) room.PinEntries[p.Id] = p;
            if (wasPlain && _options.HistoryCipher != null) SavePins(room);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not read the pinned messages: " + ex.Message);
        }
    }

    private void SavePins(ChatRoom room)
    {
        if (_options.SoundboardDirectory is not { } directory) return;
        try
        {
            StoredPin[] all;
            lock (room.PinGate) all = room.PinEntries.Values.ToArray();
            Directory.CreateDirectory(directory);
            var path = PinsFile(directory, room);
            var json = JsonSerializer.SerializeToUtf8Bytes(all, Json);
            File.WriteAllBytes(path + ".tmp", _options.HistoryCipher is { } cipher ? cipher.SealFile(Path.GetFileName(path), json) : json);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not save the pinned messages: " + ex.Message);
        }
    }

    private static PinnedMessage ToInfo(StoredPin p) =>
        new(p.Id, p.Chan, p.MsgKey, new PeerId(p.MsgFrom), p.MsgName, p.Text, DateTimeOffset.FromUnixTimeMilliseconds(p.MsgTs),
            new PeerId(p.From), p.PinnerName, DateTimeOffset.FromUnixTimeMilliseconds(p.At));

    private bool PinCounts(ChatRoom room, StoredPin p) =>
        !p.Deleted && IsValidPeerId(p.From) && !IsBlocked(new PeerId(p.From)) && !IsBannedIn(room, new PeerId(p.From)) && !PinTakenDown(room, p) && !PinnedMessageDeleted(room, p)
        // Nor what someone banned or blocked wrote, whoever pinned it: their messages are not shown, so neither is the pin's copy of one.
        && !(IsValidPeerId(p.MsgFrom) && (IsBlocked(new PeerId(p.MsgFrom)) || IsBannedIn(room, new PeerId(p.MsgFrom))));

    // The message was deleted (by an admin, or by its author: an order of the author's account counts for their own messages only): its pin goes with it.
    // Read from the orders, not from the history, so it holds when the message itself is no longer held; PruneMods keeps the order of a pinned message.
    private bool PinnedMessageDeleted(ChatRoom room, StoredPin p)
    {
        var view = Moderation(room);
        if (view.Messages.Count == 0 && view.OwnDeletes.Count == 0) return false;
        return view.Messages.Contains(p.MsgKey)
               || (view.OwnDeletes.TryGetValue(p.MsgKey, out var signers) && IsValidPeerId(p.MsgFrom) && signers.Contains(AuthorOfDevice(p.MsgFrom).Value));
    }

    /// <summary>The keys of the messages that have a live pin, whose delete orders are not forgotten with the old ones.</summary>
    private HashSet<string> PinnedMessageKeys(ChatRoom room)
    {
        lock (room.PinGate) return room.PinEntries.Values.Where(p => !p.Deleted).Select(p => p.MsgKey).ToHashSet();
    }

    // The pin's words: what the message says now when it is held and was edited (EditMessage), else the copy made when it was pinned (the message may have aged out).
    private PinnedMessage WithCurrentWords(ChatRoom room, PinnedMessage pin)
    {
        if (GetMessage(room, pin.MessageKey) is not { Edited: true } edited) return pin;
        var words = edited.Parts.Body;
        return pin with { Text = words.Length <= PinLimits.MaxText ? words : words[..(char.IsHighSurrogate(words[PinLimits.MaxText - 1]) ? PinLimits.MaxText - 1 : PinLimits.MaxText)], Edited = true };
    }

    private bool PinTakenDown(ChatRoom room, StoredPin p)
    {
        var view = Moderation(room);
        // A member's own order counts only for a pin of their account, one of whose devices signed it.
        return view.Pins.Contains(p.Id) || (view.OwnPinDeletes.TryGetValue(p.Id, out var signers) && signers.Contains(AuthorOfDevice(p.From).Value));
    }

    // The pins that show: not removed, not by someone blocked or banned, and one pin for each message (two members pinning the same message at once is one pin: the
    // earlier, then the lower id, so that every member sees the same one).
    internal IReadOnlyList<PinnedMessage> GetPins(ChatRoom room, string? channel)
    {
        StoredPin[] all;
        lock (room.PinGate) all = room.PinEntries.Values.ToArray();
        return all.Where(p => (channel == null || p.Chan == channel) && PinCounts(room, p))
            .GroupBy(p => (p.Chan, p.MsgKey)).Select(g => g.OrderBy(p => p.At).ThenBy(p => p.Id, StringComparer.Ordinal).First())
            .OrderByDescending(p => p.At).ThenBy(p => p.Id, StringComparer.Ordinal).Select(p => WithCurrentWords(room, ToInfo(p))).ToList();
    }

    private int LivePinsIn(ChatRoom room, string channel)
    {
        StoredPin[] all;
        lock (room.PinGate) all = room.PinEntries.Values.Where(p => p.Chan == channel && !p.Deleted).ToArray();
        return all.Where(p => PinCounts(room, p)).Select(p => p.MsgKey).Distinct().Count();
    }

    internal PinnedMessage PinMessage(ChatRoom room, ChatMessage message)
    {
        string channel = message.Channel ?? RoomChannels.DefaultText;
        if (FindChannel(room, channel) is not { Kind: ChannelKind.Text })
            throw new InvalidOperationException("That message is not in a text channel of this room.");
        var key = SignedMessage.KeyOf(message.From.Id.Value, message.Id);
        var already = GetPins(room, channel).FirstOrDefault(p => p.MessageKey == key);
        if (already != null) return already;
        if (LivePinsIn(room, channel) >= PinLimits.PerChannel)
            throw new InvalidOperationException($"This channel has {PinLimits.PerChannel} pinned messages, which is as many as it can hold. Someone has to unpin one first.");
        string text = message.Parts.Body;
        if (text.Length == 0 && message.Attachment != null) text = "[" + message.Attachment.FileName + "]";
        long at;
        lock (room.PinGate) at = Math.Max(NextTimestamp(), (room.PinEntries.Count == 0 ? 0 : room.PinEntries.Values.Max(p => p.Ts)) + 1);
        var entry = SignedPin.Create(_identity, room.Key, channel, key, message.From.Id.Value, message.From.DisplayName, DisplayName, text, message.Timestamp.ToUnixTimeMilliseconds(), at);
        PublishPin(room, entry);
        return ToInfo(entry);
    }

    internal void UnpinMessage(ChatRoom room, string pinId)
    {
        StoredPin? pin;
        lock (room.PinGate) room.PinEntries.TryGetValue(pinId, out pin);
        if (pin == null || pin.Deleted) throw new KeyNotFoundException("There is no such pin.");
        if (pin.From == Id.Value)
        {
            // Later than every statement seen, not just than the clock, so that a slow clock cannot leave the pin up.
            long ts = Math.Max(NextTimestamp(), pin.Ts + 1);
            PublishPin(room, SignedPin.CreateRemoval(_identity, room.Key, pin, ts));
            return;
        }
        // A pin from another of your devices (whose own statement only that device can sign) or someone else's: the account's own order, or an admin's.
        if (RoleIn(room, AccountId) < RoomRole.Admin && !IsMyDevice(new PeerId(pin.From)))
            throw new InvalidOperationException("Only the person who pinned a message, or the owner and admins of the room, can unpin it.");
        PublishMod(room, SignedMod.DeletePin, pinId, "");
        room.RaisePinsChanged();
    }

    // Only so many removed pins per person are kept; the oldest are forgotten. Call with PinGate held.
    private static void ForgetOldPinRemovals(ChatRoom room, string from)
    {
        foreach (var p in room.PinEntries.Values.Where(p => p.Deleted && p.From == from).OrderByDescending(p => p.Ts).Skip(PinLimits.RemovedPerMember).ToList())
            room.PinEntries.Remove(p.Id);
    }

    internal void PublishPin(ChatRoom room, StoredPin entry)
    {
        entry = entry with { Pq = entry.Pq ?? OwnPqFor(AuthorOfDevice(entry.From), SignedPin.PqPayload(room.Key, entry)) };
        lock (room.PinGate) { room.PinEntries[entry.Id] = entry; ForgetOldPinRemovals(room, entry.From); }
        SavePins(room);
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire { Type = Wire.Pin, Room = RefTo(room, member), Pn = new[] { entry } });
        room.RaisePinsChanged();
    }

    private void SendPinsTo(ChatRoom room, PeerState peer)
    {
        BackfillOwnPinPq(room);
        StoredPin[] all;
        lock (room.PinGate) all = room.PinEntries.Values.ToArray();
        for (int i = 0; i < all.Length; i += PinBatch)
            Send(peer.Connection, new Wire { Type = Wire.Pin, Room = RefTo(room, peer), Pn = all.Skip(i).Take(PinBatch).ToArray() });
    }

    private void OnPins(PeerState peer, ChatRoom room, StoredPin[] pins, IReadOnlyDictionary<string, byte[]> keys)
    {
        bool newKeys = false, gained = false;
        var accepted = new List<StoredPin>();
        foreach (var sent in pins.Take(PinBatch * 2))
        {
            if (sent == null) continue;
            var p = sent with { Pq = SignedMessage.Trimmed(sent.Pq) };
            if (!IsValidPeerId(p.From) || IsBannedIn(room, new PeerId(p.From)) || !SignedPin.Verify(p, room.Key)) continue;
            var author = AuthorOfDevice(p.From);
            if (!TakesPq(author, SignedPin.PqPayload(room.Key, p), p.Pq, keys, "a pinned message", out bool proven)) continue;
            // A new pin into a full channel is not taken (and so not passed on); changes to pins we already have always are.
            bool known;
            lock (room.PinGate) known = room.PinEntries.ContainsKey(p.Id);
            if (!known && !p.Deleted && FindChannel(room, p.Chan) is { Kind: ChannelKind.Text } && LivePinsIn(room, p.Chan) >= PinLimits.PerChannel) continue;
            lock (room.PinGate)
            {
                if (room.PinEntries.TryGetValue(p.Id, out var old))
                {
                    // The same entry, now signed this way.
                    if (proven && old.Pq == null && old.Sig == p.Sig) { room.PinEntries[p.Id] = p; newKeys |= KeepPqKeys(author, p.Pq, keys); gained = true; continue; }
                    // Only a removal can follow a pin, and it counts if it is newer and from the same account (the id already ties it to the one who pinned).
                    if (old.Deleted || !p.Deleted || old.Ts >= p.Ts) continue;
                }
                else if (p.Deleted && p.Ts == p.At) continue;   // a removal that is not later than its pin is no removal
                room.PinEntries[p.Id] = p;
                ForgetOldPinRemovals(room, p.From);
            }
            newKeys |= KeepPqKeys(author, p.Pq, keys);
            accepted.Add(p);
        }
        if (newKeys) SavePqKeys();
        if (gained && accepted.Count == 0) SavePins(room);
        if (accepted.Count == 0) return;
        SavePins(room);
        foreach (var p in accepted)
            Relay(peer, room, p.From, reference => new Wire { Type = Wire.Pin, Room = reference, Pn = new[] { p } });
        room.RaisePinsChanged();
    }
}
