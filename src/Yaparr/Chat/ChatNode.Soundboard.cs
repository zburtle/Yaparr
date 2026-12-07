using System.Collections.Concurrent;
using System.Text.Json;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

// A room's soundboard: a list of short sounds that any member can add and that is passed around the room like presence
// (each entry signed by whoever added it, the newest statement about an entry winning). The sound files travel like pictures,
// from any member that has them. Playing one sends a small signed message; everyone in the voice channel who has the sound
// plays it from their own copy, so a press costs a few hundred bytes however many people listen.
public sealed partial class ChatNode
{
    private const int SoundBatch = 32;
    private static readonly TimeSpan PlayMaxAge = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, long> _seenPlays = new();
    private readonly ConcurrentDictionary<string, long> _lastPlayAt = new();
    private readonly ConcurrentDictionary<string, Task<bool>> _soundFetches = new();

    private static string SoundsFile(string directory, ChatRoom room) => Path.Combine(directory, room.Key + ".sounds.json");

    // A room's list of sounds is sealed with the history key when the app has one (as the history files and the sound files are), so a copy of the folder
    // (a backup, a synced drive, a stolen disk) does not show the names of a room's sounds or who added them; the sealed file is tied to its own name. A list
    // written by an earlier version is plain JSON: it is still read, and written back sealed. Returns null when the file cannot be opened (sealed with another
    // key, or changed); <paramref name="wasPlain"/> says it was an earlier version's.
    private byte[]? ReadSoundsFile(string path, out bool wasPlain)
    {
        wasPlain = false;
        var bytes = File.ReadAllBytes(path);
        if (!HistoryCipher.IsSealedFile(bytes.AsSpan(0, Math.Min(bytes.Length, HistoryCipher.SealedFileMagicLength))))
        {
            wasPlain = true;
            return bytes;
        }
        if (_options.HistoryCipher is not { } cipher) return null;
        using var stream = new MemoryStream(bytes);
        return cipher.OpenFileRange(Path.GetFileName(path), stream, 0, int.MaxValue);
    }

    private void LoadSounds(ChatRoom room)
    {
        if (_options.SoundboardDirectory is not { } directory) return;
        try
        {
            var path = SoundsFile(directory, room);
            if (!File.Exists(path)) return;
            var bytes = ReadSoundsFile(path, out bool wasPlain);
            if (bytes == null)
            {
                // Kept aside rather than written over: the list comes back from the other members, and the file may be readable with the right key.
                _options.Log?.Invoke("could not open the soundboard of a room (sealed with another key, or changed); it is kept aside and the list is fetched from the others");
                File.Move(path, path + ".unreadable", overwrite: true);
                return;
            }
            var stored = JsonSerializer.Deserialize<StoredSound[]>(bytes, Json) ?? Array.Empty<StoredSound>();
            lock (room.SoundGate)
                foreach (var s in stored.Where(s => s != null && SignedSound.Verify(s, room.Key))) room.SoundEntries[s.Id] = s;
            if (wasPlain && _options.HistoryCipher != null) SaveSounds(room);   // written back sealed
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not read the soundboard: " + ex.Message);
        }
    }

    private void SaveSounds(ChatRoom room)
    {
        if (_options.SoundboardDirectory is not { } directory) return;
        try
        {
            StoredSound[] all;
            lock (room.SoundGate) all = room.SoundEntries.Values.ToArray();
            Directory.CreateDirectory(directory);
            var path = SoundsFile(directory, room);
            var json = JsonSerializer.SerializeToUtf8Bytes(all, Json);
            File.WriteAllBytes(path + ".tmp", _options.HistoryCipher is { } cipher ? cipher.SealFile(Path.GetFileName(path), json) : json);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not save the soundboard: " + ex.Message);
        }
    }

    private SoundInfo ToInfo(StoredSound s) =>
        new(s.Id, s.Name, new PeerId(s.From), s.OwnerName, s.Hash, s.Size, TimeSpan.FromMilliseconds(s.Ms), _blobs.Has(s.Hash));

    internal IReadOnlyList<SoundInfo> GetSounds(ChatRoom room)
    {
        List<StoredSound> live;
        lock (room.SoundGate) live = room.SoundEntries.Values.Where(s => !s.Deleted).ToList();
        // A name an owner or admin gave a sound that was not theirs counts until the sound's own owner renames it again.
        var names = Moderation(room).SoundNames;
        return live.Where(s => IsValidPeerId(s.From) && !IsBlocked(new PeerId(s.From)) && !IsBannedIn(room, new PeerId(s.From)) && !IsSoundDeleted(room, s.Id))
            .Select(s => names.TryGetValue(s.Id, out var renamed) && renamed.Ts > s.Ts ? ToInfo(s) with { Name = renamed.Name } : ToInfo(s))
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
    }

    internal SoundClip? ReadSound(ChatRoom room, string id)
    {
        StoredSound? s;
        lock (room.SoundGate) room.SoundEntries.TryGetValue(id, out s);
        if (s == null || s.Deleted || IsSoundDeleted(room, id) || _blobs.Read(s.Hash) is not { } data) return null;
        return SoundClip.TryParse(data, out var clip) ? clip : null;
    }

    internal SoundInfo AddSound(ChatRoom room, string name, SoundClip clip)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("A sound needs a name.");
        if (CountLive(room) >= SoundLimits.PerRoom)
            throw new InvalidOperationException($"This room's soundboard is full ({SoundLimits.PerRoom} sounds). Someone has to remove a sound first.");
        var hash = SoundClip.HashOf(clip.Data);
        _blobs.Save(hash, clip.Data);
        var entry = SignedSound.Create(_identity, room.Key, SignedSound.NewId(), name, DisplayName, hash, clip.Data.Length, (int)clip.Duration.TotalMilliseconds, NextTimestamp(), deleted: false);
        PublishSound(room, entry);
        return ToInfo(entry);
    }

    internal void RenameSound(ChatRoom room, string id, string name)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("A sound needs a name.");
        // Someone else's sound can be renamed by the owner and the admins of the room.
        StoredSound? existing;
        lock (room.SoundGate) room.SoundEntries.TryGetValue(id, out existing);
        if (existing is { Deleted: false } && !IsOwnDevice(existing.From))
        {
            RenameSoundAsAdmin(room, id, name);
            return;
        }
        var own = OwnSound(room, id);
        PublishSound(room, SignedSound.Create(_identity, room.Key, id, name, own.OwnerName, own.Hash, own.Size, own.Ms, NextTimestamp(), deleted: false));
    }

    internal void RemoveSound(ChatRoom room, string id)
    {
        var own = OwnSound(room, id);
        PublishSound(room, SignedSound.Create(_identity, room.Key, id, own.Name, own.OwnerName, own.Hash, own.Size, own.Ms, NextTimestamp(), deleted: true));
    }

    // Only the member who added a sound can change or remove it.
    private StoredSound OwnSound(ChatRoom room, string id)
    {
        StoredSound? s;
        lock (room.SoundGate) room.SoundEntries.TryGetValue(id, out s);
        if (s == null || s.Deleted) throw new KeyNotFoundException("There is no such sound.");
        // Any of your devices may change what one of them added.
        if (!IsOwnDevice(s.From)) throw new InvalidOperationException("Only the person who added a sound can change or remove it.");
        return s;
    }

    // How many sounds count against the limits: not removed by their owner and not removed by an admin. Read from a copy, since asking
    // whether an admin removed one takes another lock.
    private int CountLive(ChatRoom room)
    {
        StoredSound[] all;
        lock (room.SoundGate) all = room.SoundEntries.Values.ToArray();
        return all.Count(s => !s.Deleted && !IsSoundDeleted(room, s.Id));
    }

    // Only so many removed sounds per person are kept; the oldest are forgotten. Call with SoundGate held.
    private static List<string> ForgetOldRemovals(ChatRoom room, string from)
    {
        var removed = room.SoundEntries.Values.Where(s => s.Deleted && s.From == from).OrderByDescending(s => s.Ts).Skip(SoundLimits.RemovedPerMember).ToList();
        foreach (var s in removed) room.SoundEntries.Remove(s.Id);
        return removed.Select(s => s.Hash).ToList();
    }

    // The files of the sounds that are on a soundboard: from the rooms we are in (not counting what an admin took down), and from the
    // lists of rooms we are not in at the moment, which are read from disk.
    private HashSet<string> LiveSoundHashes()
    {
        var hashes = new HashSet<string>();
        var joined = new HashSet<string>();
        foreach (var room in _rooms.Values)
        {
            joined.Add(room.Key);
            StoredSound[] all;
            lock (room.SoundGate) all = room.SoundEntries.Values.ToArray();
            foreach (var s in all.Where(s => !s.Deleted && !IsSoundDeleted(room, s.Id))) hashes.Add(s.Hash);
        }
        if (_options.SoundboardDirectory is { } directory && Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.sounds.json"))
            {
                var name = Path.GetFileName(file);
                if (joined.Contains(name[..^".sounds.json".Length])) continue;
                try
                {
                    if (ReadSoundsFile(file, out _) is not { } bytes) continue;   // one that cannot be opened keeps nothing alive
                    foreach (var s in JsonSerializer.Deserialize<StoredSound[]>(bytes, Json) ?? Array.Empty<StoredSound>())
                        if (s is { Deleted: false }) hashes.Add(s.Hash);
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            }
        }
        AddLiveGifHashes(hashes);
        return hashes;
    }

    // A sound that was removed, or changed to another file, no longer needs its file unless another sound (here or in another room) is the same file.
    private void ReleaseSoundFiles(IEnumerable<string> hashes)
    {
        var candidates = hashes.Distinct().ToList();
        if (candidates.Count == 0) return;
        var live = LiveSoundHashes();
        foreach (var hash in candidates.Where(h => !live.Contains(h))) _blobs.Delete(hash);
    }

    internal void PublishSound(ChatRoom room, StoredSound entry)
    {
        entry = entry with { Pq = entry.Pq ?? OwnPqFor(AuthorOfDevice(entry.From), SignedSound.PqPayload(room.Key, entry)) };
        if (entry.From == Id.Value && entry.Acct == null && OwnAccountProof() is (string acct, string cert)) entry = entry with { Acct = acct, Cert = cert };
        List<string> forgotten;
        lock (room.SoundGate) { room.SoundEntries[entry.Id] = entry; forgotten = ForgetOldRemovals(room, entry.From); }
        SaveSounds(room);
        ReleaseSoundFiles(entry.Deleted ? forgotten.Append(entry.Hash) : forgotten);
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire { Type = Wire.Sound, Room = RefTo(room, member), Snd = new[] { entry } });
        room.RaiseSoundsChanged();
    }

    private void SendSoundsTo(ChatRoom room, PeerState peer)
    {
        BackfillOwnSoundPq(room);
        StoredSound[] all;
        lock (room.SoundGate) all = room.SoundEntries.Values.ToArray();
        for (int i = 0; i < all.Length; i += SoundBatch)
            Send(peer.Connection, new Wire { Type = Wire.Sound, Room = RefTo(room, peer), Snd = all.Skip(i).Take(SoundBatch).ToArray() });
    }

    private void OnSounds(PeerState peer, ChatRoom room, StoredSound[] sounds, IReadOnlyDictionary<string, byte[]> keys)
    {
        bool newKeys = false, gained = false;
        var accepted = new List<StoredSound>();
        var unused = new List<string>();
        foreach (var sent in sounds.Take(SoundBatch * 2))
        {
            var s = sent with { Pq = SignedMessage.Trimmed(sent.Pq) };
            if (!IsValidPeerId(s.From) || IsBannedIn(room, new PeerId(s.From)) || !SignedSound.Verify(s, room.Key)) continue;
            LearnAccount(s.Pub, s.From, s.Acct, s.Cert);
            var author = AuthorOfDevice(s.From);
            if (!TakesPq(author, SignedSound.PqPayload(room.Key, s), s.Pq, keys, "a sound", out bool proven)) continue;
            bool known;
            lock (room.SoundGate) known = room.SoundEntries.ContainsKey(s.Id);
            // A new sound over the limits is not taken (and so not passed on); changes to sounds we already have always are.
            if (!known && !s.Deleted && CountLive(room) >= SoundLimits.PerRoom) continue;
            lock (room.SoundGate)
            {
                // A change by another device of the same person counts as theirs.
                if (room.SoundEntries.TryGetValue(s.Id, out var old) && (!SameOwner(old.From, s.From) || old.Ts >= s.Ts))
                {
                    // The same entry, now signed this way.
                    if (proven && old.Pq == null && old.Sig == s.Sig) { room.SoundEntries[s.Id] = s; newKeys |= KeepPqKeys(author, s.Pq, keys); gained = true; }
                    continue;
                }
                // The file of a sound that was removed or replaced is let go once the list is saved.
                if (old != null && old.Hash != s.Hash) unused.Add(old.Hash);
                if (s.Deleted) unused.Add(s.Hash);
                room.SoundEntries[s.Id] = s;
                unused.AddRange(ForgetOldRemovals(room, s.From));
            }
            newKeys |= KeepPqKeys(author, s.Pq, keys);
            accepted.Add(s);
        }
        if (newKeys) SavePqKeys();
        if (gained && accepted.Count == 0) SaveSounds(room);
        if (accepted.Count == 0) return;
        SaveSounds(room);
        ReleaseSoundFiles(unused);
        foreach (var s in accepted)
            Relay(peer, room, s.From, reference => new Wire { Type = Wire.Sound, Room = reference, Snd = new[] { s } });
        room.RaiseSoundsChanged();
        FetchMissingSounds(room);
    }

    /// <summary>Starts downloading the sounds of a room that are not on this computer yet.</summary>
    private void FetchMissingSounds(ChatRoom room)
    {
        List<StoredSound> missing;
        lock (room.SoundGate) missing = room.SoundEntries.Values.Where(s => !s.Deleted && !IsSoundDeleted(room, s.Id) && !_blobs.Has(s.Hash)).ToList();
        foreach (var s in missing.Where(s => IsValidPeerId(s.From) && !IsBlocked(new PeerId(s.From))))
            _ = FetchSoundAsync(room, s);
    }

    private Task<bool> FetchSoundAsync(ChatRoom room, StoredSound s)
    {
        if (_blobs.Has(s.Hash)) return Task.FromResult(true);
        lock (_soundFetches)
        {
            if (_soundFetches.TryGetValue(s.Hash, out var running) && !running.IsCompleted) return running;
            var task = Task.Run(async () =>
            {
                var a = new Attachment(s.Hash, "sound", s.Size, "audio/x-yaparr-sound", 0, 0);
                foreach (var holder in room.MemberStates.Values.OrderByDescending(m => m.Id.Value == s.From).ThenBy(m => IsMetered(m.Connection)))
                {
                    byte[]? data = null;
                    try { data = await FetchFromAsync(holder, a, _cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }
                    if (data == null || !SoundClip.TryParse(data, out _)) continue;
                    _blobs.Save(s.Hash, data);
                    // The sound may have been removed while its file was on the way, and then nothing else would ever delete it.
                    ReleaseSoundFiles(new[] { s.Hash });
                    room.RaiseSoundsChanged();
                    return true;
                }
                return false;
            });
            _soundFetches[s.Hash] = task;
            return task;
        }
    }

    internal bool PlaySound(ChatRoom room, string id)
    {
        if (room.ActiveVoice is not { } session || session.Deafened) return false;
        var clip = ReadSound(room, id);
        if (clip == null) return false;
        StoredSound s;
        lock (room.SoundGate) s = room.SoundEntries[id];
        var play = SignedSound.CreatePlay(_identity, room.Key, id, s.Hash, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        play = play with { Pq = OwnPqFor(AccountId, SignedSound.PqPayload(room.Key, play)) };
        _seenPlays[play.Id] = Environment.TickCount64;
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire { Type = Wire.Play, Room = RefTo(room, member), Pl = play });
        session.PlaySound(Id, id, clip);
        room.RaiseSoundPlayed(Id, ToInfo(s));
        return true;
    }

    private void OnPlay(PeerState peer, ChatRoom room, StoredPlay sent, IReadOnlyDictionary<string, byte[]> keys)
    {
        var play = sent with { Pq = SignedMessage.Trimmed(sent.Pq) };
        if (!IsValidPeerId(play.From) || !SignedSound.VerifyPlay(play, room.Key, PlayMaxAge)) return;
        // Before it counts as seen, so that a copy that lost its signature on the way does not stop the whole one.
        var author = AuthorOfDevice(play.From);
        if (!TakesPq(author, SignedSound.PqPayload(room.Key, play), play.Pq, keys, "a played sound", out _)) return;
        if (KeepPqKeys(author, play.Pq, keys)) SavePqKeys();
        if (!_seenPlays.TryAdd(play.Id, Environment.TickCount64)) return;
        Relay(peer, room, play.From, reference => new Wire { Type = Wire.Play, Room = reference, Pl = play });

        var from = new PeerId(play.From);
        if (from == Id || IsBlocked(from) || IsBannedIn(room, from) || room.ActiveVoice is not { } session) return;
        // Only people in the voice channel can play sounds into it.
        lock (room.IndirectGate)
            if (!room.Voice.TryGetValue(from, out var voice) || !voice.State.Active || (voice.State.Chan ?? RoomChannels.DefaultVoice) != session.ChannelId) return;

        long now = Environment.TickCount64;
        string key = room.Key + from.Value;
        if (_lastPlayAt.TryGetValue(key, out var last) && now - last < _options.SoundboardMinInterval.TotalMilliseconds) return;
        _lastPlayAt[key] = now;

        StoredSound? s;
        lock (room.SoundGate) room.SoundEntries.TryGetValue(play.Sound, out s);
        if (s == null || s.Deleted || IsSoundDeleted(room, s.Id) || s.Hash != play.Hash) return;
        if (ReadSound(room, s.Id) is not { } clip)
        {
            _ = FetchSoundAsync(room, s);
            return;
        }
        session.PlaySound(from, s.Id, clip);
        room.RaiseSoundPlayed(from, ToInfo(s));
    }

    private void MaintainSounds(ChatRoom room, long now)
    {
        if (room.ActiveVoice != null && now - room.LastSoundFetchAt >= 15_000)
        {
            room.LastSoundFetchAt = now;
            FetchMissingSounds(room);
        }
        long cutoff = now - (long)PlayMaxAge.TotalMilliseconds * 2;
        foreach (var kv in _seenPlays.Where(kv => kv.Value < cutoff).ToList()) _seenPlays.TryRemove(kv.Key, out _);
        foreach (var kv in _lastPlayAt.Where(kv => kv.Value < cutoff).ToList()) _lastPlayAt.TryRemove(kv.Key, out _);
    }
}
