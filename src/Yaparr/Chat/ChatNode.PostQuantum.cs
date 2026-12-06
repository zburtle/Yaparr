using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>What is known of the ML-DSA key of the person at the other end of a connection (see <c>docs/post-quantum-signatures.md</c>).</summary>
public enum PostQuantumIdentity
{
    /// <summary>They have not shown one: an older version, or not yet.</summary>
    Unproven,
    /// <summary>They proved they hold a key that is remembered for them (from now on, if this is the first time).</summary>
    Verified,
    /// <summary>They proved a key, but not the one remembered for them. It is not remembered unless the person says so (<see cref="ChatNode.TrustNewPostQuantumKey"/>).</summary>
    Changed,
}

/// <summary>Someone whose ML-DSA key is not the one remembered for them, waiting for the person to say whether to trust it.</summary>
public sealed record ChangedKey(PeerId Account, string Name);

/// <summary>An ML-DSA public key and its holder's signature over this connection, both base64.</summary>
internal sealed record WirePqProof(string K, string S);

// An account's id is the hash of its ECDSA key, so it cannot vouch for an ML-DSA one: a person's is remembered from the first time they show it, over a
// connection whose own keys are post-quantum. Both the account's own seed and what is remembered of others are entries of the account, so they go where
// its other secrets go: its devices, a linked device, the backups.
public sealed partial class ChatNode
{
    private const string PqSeedPrefix = "pqs:", PqTrustPrefix = "pqt:";
    private const int MaxPqKeys = 3, MaxPqKeysRemembered = 8, MaxPqPeople = 4000;
    private const string PqProofContext = "yaparr-pq-proof-v1";

    private readonly object _pqGate = new();
    private readonly ConcurrentDictionary<PeerId, (string[] Keys, string Name)> _pqOffered = new();   // of a person whose key changed, until it is trusted

    /// <summary>Someone showed an ML-DSA key that is not the one remembered for them: they restored a backup from before they had one, or someone is pretending to be them.</summary>
    public event Action<PeerInfo>? PostQuantumKeyChanged;

    // The account's seeds, usually one. Two devices that each made one before they heard of each other leave two, and both are kept and proved.
    private List<byte[]> PqSeeds()
    {
        List<AccountEntry> entries;
        lock (_acctGate) entries = _acct.Values.Where(e => !e.Deleted && e.Value != null && e.Key.StartsWith(PqSeedPrefix, StringComparison.Ordinal))
            .OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        var seeds = new List<byte[]>();
        foreach (var e in entries)
        {
            try { if (Convert.FromBase64String(e.Value!) is { Length: MlDsa.SeedLength } seed) seeds.Add(seed); }
            catch (FormatException) { }
        }
        return seeds.Take(MaxPqKeys).ToList();
    }

    private List<byte[]> EnsurePqSeeds()
    {
        lock (_pqGate)
        {
            if (PqSeeds() is { Count: > 0 } known) return known;
            var seed = MlDsa.NewSeed();
            Stamp(PqSeedPrefix + PqHash(MlDsa.PublicKey(seed))[..24], Convert.ToBase64String(seed), deleted: false);
            return new List<byte[]> { seed };
        }
    }

    /// <summary>
    /// The account's post-quantum signing seed as account entries, made now if there is none. Call before linking a device, so it starts with the same key
    /// instead of making its own: people would see that as a changed key. A code that leaves the other entries out still takes these.
    /// </summary>
    public IReadOnlyList<AccountEntry> PostQuantumKeyEntries()
    {
        EnsurePqSeeds();
        lock (_acctGate) return _acct.Values.Where(e => !e.Deleted && e.Key.StartsWith(PqSeedPrefix, StringComparison.Ordinal)).ToList();
    }

    private static string PqHash(byte[] publicKey) => Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();

    // What is signed: this connection's session (which its post-quantum key exchange made), who is proving, and to whom.
    private static byte[] PqProofPayload(byte[] session, PeerId device, PeerId account, PeerId to)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(PqProofContext); w.Write(session.Length); w.Write(session); w.Write(device.Value); w.Write(account.Value); w.Write(to.Value);
        }
        return ms.ToArray();
    }

    // Only over a connection with post-quantum keys: over any other, someone who breaks ECDH later learns nothing worth having from a signature, but could
    // not have been told apart from the person now. Your own devices are known already.
    private void SendPqProof(PeerState peer)
    {
        var conn = peer.Connection;
        if (!conn.IsPostQuantum || conn.SessionId is not { } session || IsSibling(peer) || peer.Id == Id) return;
        var payload = PqProofPayload(session, Id, AccountId, peer.Id);
        var proofs = EnsurePqSeeds().Select(seed => new WirePqProof(Convert.ToBase64String(MlDsa.PublicKey(seed)), Convert.ToBase64String(MlDsa.Sign(seed, payload)))).ToArray();
        Send(conn, new Wire { Type = Wire.PqIdentity, Pq = proofs });
    }

    private void OnPqProof(PeerState peer, WirePqProof[] proofs)
    {
        var conn = peer.Connection;
        // One proof to a connection: checking them costs time, and a second says nothing new.
        if (!conn.IsPostQuantum || conn.SessionId is not { } session || IsSibling(peer) || peer.PqSession is { } done && done.AsSpan().SequenceEqual(session)) return;
        peer.PqSession = session;
        var payload = PqProofPayload(session, peer.Id, peer.AccountId, Id);
        var shown = new List<string>();
        var shownKeys = new Dictionary<string, byte[]>();
        foreach (var proof in proofs.Take(MaxPqKeys))
        {
            if (proof?.K is null || proof.S is null) continue;
            try
            {
                var key = Convert.FromBase64String(proof.K);
                if (!MlDsa.Verify(key, payload, Convert.FromBase64String(proof.S))) continue;
                shown.Add(PqHash(key));
                shownKeys[PqHash(key)] = key;
            }
            catch (FormatException) { }
        }
        if (shown.Count == 0) return;

        lock (_pqGate)
        {
            var account = peer.AccountId;
            var remembered = RememberedPqKeys(account);
            if (remembered.Count > 0 && !shown.Any(remembered.Contains))
            {
                _pqOffered[account] = (shown.ToArray(), peer.Info.DisplayName);
                peer.PostQuantumIdentity = PostQuantumIdentity.Changed;
            }
            else
            {
                // First seen, or one we know vouches for the others by being proved in the same breath.
                if (remembered.Count > 0 || PqPeopleRemembered() < MaxPqPeople)
                    foreach (var hash in shown.Where(h => !remembered.Contains(h)).Take(MaxPqKeysRemembered - remembered.Count))
                        RememberPqKey(account, hash);
                _pqOffered.TryRemove(account, out _);
                peer.PostQuantumIdentity = PostQuantumIdentity.Verified;
            }
        }
        // The key itself is kept too: a message left in a mailbox is signed with it but does not bring it.
        bool newKeys = false;
        foreach (var hash in RememberedPqKeys(peer.AccountId))
            if (shownKeys.TryGetValue(hash, out var remembered)) newKeys |= _pqKeys.TryAdd(hash, remembered);
        if (newKeys) SavePqKeys();

        if (peer.PostQuantumIdentity == PostQuantumIdentity.Changed)
        {
            _options.Log?.Invoke($"{peer.Id.Short} showed a post-quantum key that is not the one remembered for them");
            PostQuantumKeyChanged?.Invoke(peer.Info);
        }
    }

    private static string PqTrustKeys(PeerId account) => PqTrustPrefix + account.Value + ":";

    private HashSet<string> RememberedPqKeys(PeerId account)
    {
        var prefix = PqTrustKeys(account);
        lock (_acctGate) return _acct.Values.Where(e => !e.Deleted && e.Value != null && e.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(e => e.Value!).ToHashSet();
    }

    private int PqPeopleRemembered()
    {
        lock (_acctGate) return _acct.Keys.Count(k => k.StartsWith(PqTrustPrefix, StringComparison.Ordinal));
    }

    private void RememberPqKey(PeerId account, string hash) => Stamp(PqTrustKeys(account) + hash[..24], hash, deleted: false);

    /// <summary>
    /// Forgets the post-quantum keys remembered for a person and remembers the ones they showed instead. For when the person you know says they started again
    /// (check with them another way first). False if they have shown no other key.
    /// </summary>
    public bool TrustNewPostQuantumKey(PeerId person)
    {
        var account = AccountOf(person);
        lock (_pqGate)
        {
            if (!_pqOffered.TryRemove(account, out var shown)) return false;
            foreach (var old in RememberedPqKeys(account)) Stamp(PqTrustKeys(account) + old[..24], null, deleted: true);
            foreach (var hash in shown.Keys) RememberPqKey(account, hash);
        }
        foreach (var peer in _peers.Values.Where(p => p.AccountId == account && p.PostQuantumIdentity == PostQuantumIdentity.Changed))
            peer.PostQuantumIdentity = PostQuantumIdentity.Verified;
        // What was refused for want of their old key's signature was not kept, so everyone is asked for it again.
        foreach (var peer in _peers.Values) Send(peer.Connection, new Wire { Type = Wire.ControlGet });
        return true;
    }

    /// <summary>The people of a room (connected to this device, and those who run it) whose key changed and has not been trusted.</summary>
    public IReadOnlyList<ChangedKey> GetChangedKeys(ChatRoom room)
    {
        if (_pqOffered.IsEmpty) return Array.Empty<ChangedKey>();
        var people = room.MemberStates.Values.Select(m => m.AccountId).Concat(GetAdmins(room));
        // The owner counts even when not a member to us now: one whose new room key we refused is no longer in the same room as we are.
        return ChangedKeysAmong(room.Owner is { } owner ? people.Append(owner) : people);
    }

    /// <summary>The other person of a direct chat, if their key changed and has not been trusted.</summary>
    public IReadOnlyList<ChangedKey> GetChangedKeys(DirectChat chat) =>
        _pqOffered.IsEmpty || chat.IsNotes ? Array.Empty<ChangedKey>() : ChangedKeysAmong(new[] { AccountOf(chat.PeerId) });

    private IReadOnlyList<ChangedKey> ChangedKeysAmong(IEnumerable<PeerId> accounts)
    {
        var changed = new List<ChangedKey>();
        foreach (var account in accounts.Distinct())
        {
            if (!_pqOffered.TryGetValue(account, out var shown) || IsBlocked(account)) continue;
            // Trusted since on another of our devices.
            if (shown.Keys.Any(RememberedPqKeys(account).Contains)) continue;
            changed.Add(new ChangedKey(account, shown.Name));
        }
        return changed.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // Someone has just trusted a changed key and wants what runs our rooms again.
    private void OnControlGet(PeerState peer)
    {
        if (!peer.TryStartServing("control")) return;
        foreach (var room in _rooms.Values)
        {
            _rekeyOffers.TryRemove(room.Key + peer.Id.Value, out _);
            if (!room.MemberStates.ContainsKey(peer.Id)) continue;
            BackfillOwnPq(room);
            SendRolesTo(room, peer);
            SendModsTo(room, peer);
            SendChannelsTo(room, peer);
        }
        OfferRekeyTo(peer);
        // And what else was refused: sounds, pictures, the playlist.
        foreach (var room in _rooms.Values)
        {
            if (!room.MemberStates.ContainsKey(peer.Id)) continue;
            SendSoundsTo(room, peer);
            SendGifsTo(room, peer);
            SendPinsTo(room, peer);
            SendPlaylistTo(room, peer);
        }
        SendAvatars(peer);
    }
}
