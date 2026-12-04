using System.Collections.Concurrent;
using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>An ML-DSA signature over the same bytes as a record's ECDSA one: <paramref name="K"/> is the SHA-256 (hex) of the key that made it, <paramref name="S"/> the signature (base64).</summary>
public sealed record PqSignature(string K, string S);

// Post-quantum signatures on room control: roles, bans and other orders, channels, replacing the room's key (docs/post-quantum-signatures.md, stage 2).
// A record from a person whose ML-DSA key is remembered is only taken with a good signature by it. Records name their keys by hash; the keys themselves
// travel beside the records and are kept with the room, so they can be passed on. A key carried that way proves nothing by itself.
public sealed partial class ChatNode
{
    private const int MaxPqKeysKept = 2048, MaxPqKeysInMessage = 64;

    // What a record's post-quantum signature amounts to to us. In rising order of what it shows.
    private enum PqLevel
    {
        Refused = -1,   // their key is remembered and this is not signed with it, or a signature there is does not check out
        None = 0,       // not signed, or with a key we have not got
        Unchecked = 1,  // a good signature, by a key we cannot say is theirs
        Proven = 2,     // a good signature by a key remembered for them
    }

    // The public keys signed records and messages name, so they can be checked and passed on. One list for the node.
    private readonly ConcurrentDictionary<string, byte[]> _pqKeys = new();
    private readonly object _pqKeysFile = new();

    private string? PqKeysPath => _options.RolesDirectory is { } directory ? Path.Combine(directory, "signing-keys.json") : null;

    // Also reads what was kept with a room before there was one list.
    private void LoadPqKeys(ChatRoom room)
    {
        if (_options.RolesDirectory is not { } directory) return;
        foreach (var path in new[] { PqKeysPath!, Path.Combine(directory, room.Key + ".pqkeys.json") })
        {
            try
            {
                if (!File.Exists(path)) continue;
                foreach (var (hash, key) in ReadPqKeys(JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(path), Json), MaxPqKeysKept))
                    _pqKeys[hash] = key;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _options.Log?.Invoke("could not read the signing keys: " + ex.Message);
            }
        }
    }

    private void SavePqKeys()
    {
        if (PqKeysPath is not { } path) return;
        try
        {
            lock (_pqKeysFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(_pqKeys.Values.Select(Convert.ToBase64String).ToArray(), Json));
                File.Move(path + ".tmp", path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not save the signing keys: " + ex.Message);
        }
    }

    private static Dictionary<string, byte[]> ReadPqKeys(string[]? encoded, int max = MaxPqKeysInMessage)
    {
        var keys = new Dictionary<string, byte[]>();
        foreach (var text in (encoded ?? Array.Empty<string>()).Take(max))
        {
            if (text is null) continue;
            try
            {
                var key = Convert.FromBase64String(text);
                if (key.Length == MlDsa.PublicKeyLength) keys[PqHash(key)] = key;
            }
            catch (FormatException) { }
        }
        return keys;
    }

    // The keys to send beside some records.
    private string[]? PqKeysFor(IEnumerable<PqSignature[]?> signatures)
    {
        var keys = signatures.SelectMany(s => s ?? Array.Empty<PqSignature>()).Select(s => s?.K).OfType<string>().Distinct()
            .Select(hash => _pqKeys.TryGetValue(hash, out var key) ? Convert.ToBase64String(key) : null).OfType<string>()
            .Take(MaxPqKeysInMessage).ToArray();
        return keys.Length > 0 ? keys : null;
    }

    private static HashSet<string> OwnPqHashes(IEnumerable<byte[]> seeds) => seeds.Select(seed => PqHash(MlDsa.PublicKey(seed))).ToHashSet();

    // The keys a person's records must be signed with. Your own account's are the ones you hold; none known means nothing is required.
    private HashSet<string> PinnedPqKeys(PeerId author) => author == AccountId ? OwnPqHashes(PqSeeds()) : RememberedPqKeys(author);

    // Only call for a record whose ECDSA signature has been checked: payload and author come from it.
    private PqLevel CheckPq(PeerId author, byte[] payload, PqSignature[]? signatures, IReadOnlyDictionary<string, byte[]>? carried = null) =>
        CheckPq(author, payload, signatures, carried, out _);

    // <paramref name="wrong"/>: refused because a signature does not check out, not only because one that was expected is missing or cannot be checked.
    private PqLevel CheckPq(PeerId author, byte[] payload, PqSignature[]? signatures, IReadOnlyDictionary<string, byte[]>? carried, out bool wrong)
    {
        wrong = false;
        var pinned = PinnedPqKeys(author);
        bool good = false, bad = false;
        foreach (var signature in (signatures ?? Array.Empty<PqSignature>()).Take(MaxPqKeys))
        {
            if (signature?.K is not { } hash || signature.S is null) continue;
            if (carried == null || !carried.TryGetValue(hash, out var key))
                if (!_pqKeys.TryGetValue(hash, out key) && !(author == AccountId && TryOwnPqKey(hash, out key))) continue;
            bool verified;
            try { verified = MlDsa.Verify(key, payload, Convert.FromBase64String(signature.S)); }
            catch (FormatException) { verified = false; }
            if (!verified) { bad = true; continue; }
            if (pinned.Contains(hash)) return PqLevel.Proven;
            good = true;
        }
        wrong = bad && !good;
        if (pinned.Count > 0 || bad) return PqLevel.Refused;
        return good ? PqLevel.Unchecked : PqLevel.None;
    }

    // Another of our devices signs with the account's seed, which gives the key even if this device has not seen it yet.
    private bool TryOwnPqKey(string hash, out byte[] key)
    {
        key = PqSeeds().Select(MlDsa.PublicKey).FirstOrDefault(k => PqHash(k) == hash)!;
        return key != null;
    }

    // Keeps the keys an accepted record is signed with, so it can be passed on. True if one was new.
    private bool KeepPqKeys(PeerId author, PqSignature[]? signatures, IReadOnlyDictionary<string, byte[]> carried)
    {
        bool added = false;
        foreach (var signature in (signatures ?? Array.Empty<PqSignature>()).Take(MaxPqKeys))
        {
            if (signature?.K is not { } hash || !carried.TryGetValue(hash, out var key)) continue;
            // A full list still takes the keys of people we know.
            if (_pqKeys.Count >= MaxPqKeysKept && !PinnedPqKeys(author).Contains(hash)) continue;
            added |= _pqKeys.TryAdd(hash, key);
        }
        return added;
    }

    // Our signatures over one of our account's records, with every seed it has (usually one).
    private PqSignature[] SignPq(byte[] payload)
    {
        var signatures = new List<PqSignature>();
        bool added = false;
        foreach (var seed in EnsurePqSeeds())
        {
            var key = MlDsa.PublicKey(seed);
            var hash = PqHash(key);
            added |= _pqKeys.TryAdd(hash, key);
            signatures.Add(new PqSignature(hash, Convert.ToBase64String(MlDsa.Sign(seed, payload))));
        }
        if (added) SavePqKeys();
        return signatures.ToArray();
    }

    // Whether a record of our own account has still to be signed: one made before this version, or with a seed since replaced.
    private static bool NeedsOwnPq(PqSignature[]? signatures, HashSet<string> own) => signatures == null || !signatures.Any(s => s?.K is { } k && own.Contains(k));

    private static bool SamePq(PqSignature[]? a, PqSignature[]? b) =>
        (a ?? Array.Empty<PqSignature>()).SequenceEqual(b ?? Array.Empty<PqSignature>());

    private static PeerId AuthorOf(string pub, string acct) => PeerId.FromPublicKey(Convert.FromBase64String(acct.Length == 0 ? pub : acct));

    private void IgnoredUnsigned(ChatRoom room, PeerId author, string what) =>
        _options.Log?.Invoke($"ignored {what} in '{room.Name}' from {author.Short}: it lacks the post-quantum signature expected of them");

    // Records of our own account from before they were signed this way are signed now, so people who remember our key still take them.
    private void BackfillOwnPq(ChatRoom room)
    {
        if (room.Owner == null) return;
        var seeds = PqSeeds();
        if (seeds.Count == 0) return;
        var own = OwnPqHashes(seeds);

        bool Mine(string pub, string acct) => AuthorOf(pub, acct) == AccountId;

        List<KeyValuePair<string, StoredRole>> roles;
        lock (room.RoleGate) roles = room.RoleEntries.Where(kv => NeedsOwnPq(kv.Value.Pq, own) && Mine(kv.Value.Pub, kv.Value.Acct)).ToList();
        foreach (var (slot, r) in roles)
        {
            var signed = r with { Pq = SignPq(SignedRole.PqPayload(room.Key, r)) };
            lock (room.RoleGate) if (room.RoleEntries.TryGetValue(slot, out var now) && now.Sig == r.Sig) room.RoleEntries[slot] = signed;
        }
        if (roles.Count > 0) SaveRoles(room);

        List<KeyValuePair<string, StoredMod>> mods;
        lock (room.ModGate) mods = room.ModEntries.Where(kv => NeedsOwnPq(kv.Value.Pq, own) && Mine(kv.Value.Pub, kv.Value.Acct)).ToList();
        foreach (var (slot, m) in mods)
        {
            var signed = m with { Pq = SignPq(SignedMod.PqPayload(room.Key, m)) };
            lock (room.ModGate) if (room.ModEntries.TryGetValue(slot, out var now) && now.Sig == m.Sig) room.ModEntries[slot] = signed;
        }
        if (mods.Count > 0) SaveMods(room);

        List<KeyValuePair<string, StoredChannel>> channels;
        lock (room.ChannelGate) channels = room.ChannelEntries.Where(kv => NeedsOwnPq(kv.Value.Pq, own) && Mine(kv.Value.Pub, kv.Value.Acct)).ToList();
        foreach (var (slot, c) in channels)
        {
            var signed = c with { Pq = SignPq(SignedChannel.PqPayload(room.Key, c)) };
            lock (room.ChannelGate) if (room.ChannelEntries.TryGetValue(slot, out var now) && now.Sig == c.Sig) room.ChannelEntries[slot] = signed;
        }
        if (channels.Count > 0) SaveChannels(room);

        StoredRekey? package;
        lock (room.RekeyGate) package = room.LastRekey;
        if (package != null && NeedsOwnPq(package.Pq, own) && Mine(package.Pub, package.Acct))
        {
            var signed = package with { Pq = SignPq(SignedRekey.PqPayload(room.Key, package)) };
            lock (room.RekeyGate) if (room.LastRekey?.Sig == package.Sig) room.LastRekey = signed;
            SaveRekeyState(room);
        }
    }
}
