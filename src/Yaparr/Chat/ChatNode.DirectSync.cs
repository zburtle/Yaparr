using Yaparr.Identity;

namespace Yaparr.Chat;

// A direct message goes to every device of the person it is for. So that your own devices show the same
// conversations, each one also passes a copy of every direct message it sends or receives to your other devices,
// and two of your devices that meet swap the ones either is missing. Only a device with a certificate from your own
// account may do this, the same rule as for your other settings.
public sealed partial class ChatNode
{
    private const int DirectBatch = 40, DirectSyncKeys = 2000, DirectCatchUpMax = 1000, DirectPerFrame = 100;

    private readonly DirectHistory _directHistory;

    // Keeps a direct message and passes it to the other devices of this account. False if it was already known.
    // Only a message that proves who wrote it is passed on, because the other devices check that proof.
    private bool RecordDirect(DirectRecord record, bool mirror)
    {
        record = record with { Name = CleanName(record.Name) };
        if (!DirectHistory.IsValid(record) || !_directHistory.TryAdd(record)) return false;
        if (mirror && record.Sig.Length > 0) SendDirectRecords(_peers.Values.Where(IsSibling), new[] { record }, catchUp: false);
        return true;
    }

    private static DirectRecord IncomingRecord(PeerState peer, Wire wire, long ts) =>
        new(wire.Id!, peer.AccountId.Value, peer.Name ?? "", false, ts, wire.Text!, wire.Pub ?? "", wire.Acct ?? "", wire.Cert ?? "", wire.Sig ?? "", wire.Ts, wire.Dsg);

    // Looks at the post-quantum signature of a direct message whose other proof has been checked (or that has none, from an earlier version).
    // False: a signature is wrong and the message is refused. One without the signature expected of its author is kept, marked.
    private bool CheckDirectPq(ref DirectRecord r, IReadOnlyDictionary<string, byte[]>? carried, out bool proven)
    {
        proven = false;
        var signatures = r.Sig.Length > 0 ? SignedMessage.Trimmed(r.Pq) : null;
        r = r with { Pq = signatures, Unverified = false };
        var author = r.Mine ? AccountId : new PeerId(r.Peer);
        var payload = signatures == null ? Array.Empty<byte>() : DirectProof.PqPayload(r, AccountId);
        var level = CheckPq(author, payload, signatures, carried, out bool wrong);
        if (wrong)
        {
            _options.Log?.Invoke($"dropped a direct message from {author.Short}: its post-quantum signature is wrong");
            return false;
        }
        proven = level == PqLevel.Proven;
        if (level == PqLevel.Refused) r = r with { Unverified = true };
        return true;
    }

    // A marked message is looked at again when it is read, since their key may have been trusted since it arrived.
    private bool StillUnverified(DirectRecord r) =>
        r.Unverified && (r.Pq == null || CheckPq(r.Mine ? AccountId : new PeerId(r.Peer), DirectProof.PqPayload(r, AccountId), r.Pq) != PqLevel.Proven);

    private bool KeepDirectPqKeys(DirectRecord r, IReadOnlyDictionary<string, byte[]> carried) =>
        KeepPqKeys(r.Mine ? AccountId : new PeerId(r.Peer), r.Pq, carried);

    // The signature has to be from the device on the other end of this connection, and for the account it belongs to.
    private bool VerifyIncomingDirect(PeerState peer, Wire wire)
    {
        if (wire.Pub == null || peer.Connection.RemotePublicKey is not { } key) return false;
        try { if (!Convert.FromBase64String(wire.Pub).AsSpan().SequenceEqual(key)) return false; }
        catch (FormatException) { return false; }
        return DirectProof.Verify(IncomingRecord(peer, wire, wire.Ts), AccountId);
    }

    private void SendDirectRecords(IEnumerable<PeerState> to, IReadOnlyList<DirectRecord> records, bool catchUp)
    {
        var signed = records.Where(r => r.Sig.Length > 0).ToList();
        foreach (var sibling in to.ToList())
            for (int i = 0; i < signed.Count; i += DirectBatch)
                Send(sibling.Connection, new Wire { Type = Wire.Direct, Dm = signed.Skip(i).Take(DirectBatch).ToArray(), Cu = catchUp ? true : null });
    }

    // A device that has just connected says which messages it has; the other side sends what is missing.
    private void SendDirectSync(PeerState sibling)
    {
        Send(sibling.Connection, new Wire { Type = Wire.DirectSync, Have = _directHistory.Keys(DirectSyncKeys) });
        // The notes you deleted while it was away.
        if (_directHistory.RemovedKeys(AccountId.Value) is { Count: > 0 } removed) SendNotesRemoved(new[] { sibling }, removed);
    }

    private void OnDirectSync(PeerState peer, string[] have)
    {
        if (!IsSibling(peer)) return;
        var missing = _directHistory.Missing(new HashSet<string>(have.Take(DirectSyncKeys)), DirectCatchUpMax);
        if (missing.Count > 0) SendDirectRecords(new[] { peer }, missing, catchUp: true);
    }

    private void OnDirectRecords(PeerState peer, DirectRecord[] records, bool catchUp, IReadOnlyDictionary<string, byte[]> keys)
    {
        if (!IsSibling(peer)) return;
        bool newKeys = false;
        foreach (var r in records.Take(DirectPerFrame))
        {
            if (!DirectHistory.IsValid(r) || !DirectProof.Verify(r, AccountId)) continue;
            // Someone you have blocked on any device stays blocked on all of them.
            if (!r.Mine && IsBlocked(new PeerId(r.Peer))) continue;
            long ts = Math.Min(r.Ts, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var record = r with { Name = CleanName(r.Name), Ts = ts };
            if (!CheckDirectPq(ref record, keys, out bool proven)) continue;
            if (!_directHistory.TryAdd(record))
            {
                if (proven) _directHistory.SetVerified(record);
                continue;
            }
            newKeys |= KeepDirectPqKeys(record, keys);
            ShowDirect(record, catchUp && !record.Mine);
        }
        if (newKeys) SavePqKeys();
    }

    // A message that came from one of your other devices appears in its conversation like any other.
    private void ShowDirect(DirectRecord r, bool catchUp)
    {
        var person = new PeerId(r.Peer);
        var from = r.Mine
            ? new PeerInfo(Id, DisplayName, null, false, AccountId)
            : new PeerInfo(person, r.Name.Length > 0 ? r.Name : person.Short, null, false, person);
        var msg = BuildMessage(from, null, r.Id, r.Text, DateTimeOffset.FromUnixTimeMilliseconds(r.Ts), catchUp) with { Unverified = StillUnverified(r) };
        bool existed = _directChats.ContainsKey(person);
        var chat = GetDirectChat(person);
        if (!existed) IncomingDirectChat?.Invoke(chat);
        chat.RaiseMessage(msg);
        AutoFetch(msg, trustedOnly: !r.Mine && !IsAcquaintanceAccount(person));
    }

    private bool IsAcquaintanceAccount(PeerId account) =>
        _pinned.ContainsKey(account.Value) || DevicesOf(account).Any(IsAcquaintance)
        || _rooms.Values.Any(r => r.MemberStates.Keys.Any(k => AccountOf(k) == account));

    /// <summary>The conversations that have messages kept, so an app can show them again after a restart. The chat with yourself (<see cref="NotesChat"/>) is always the first.</summary>
    public IReadOnlyList<DirectChat> StoredDirectChats =>
        _directHistory.Peers().Where(p => p != AccountId.Value).Select(p => GetDirectChat(new PeerId(p))).Prepend(NotesChat).ToList();

    /// <summary>
    /// The reactions on the messages with these keys in a direct chat: yours and the other person's. Without keys, those on the messages
    /// <see cref="GetDirectHistory"/> returns.
    /// </summary>
    internal ReactionSet GetDirectReactions(PeerId person, IReadOnlyCollection<string>? keys = null)
    {
        keys ??= _directHistory.Newest(person.Value, InitialHistoryPerChannel).Select(r => ChatMessage.KeyOf(r.Mine ? Id : person, r.Id)).ToList();
        return ReactionTally.Build(_directHistory.ReactionsTo(person.Value, keys).Select(r => (DirectHistory.Key(r), r.Mine ? AccountId.Value : person.Value, r.Ts, r.Text)),
            from => new PeerId(from), account => account != AccountId && IsBlocked(account));
    }

    private ChatMessage ToDirectMessage(DirectRecord r, PeerId person) => BuildMessage(
        r.Mine ? new PeerInfo(Id, DisplayName, null, false, AccountId) : new PeerInfo(person, r.Name.Length > 0 ? r.Name : person.Short, null, false, person),
        null, r.Id, r.Text, DateTimeOffset.FromUnixTimeMilliseconds(r.Ts)) with { Unverified = StillUnverified(r) };

    private bool IsShownDirect(DirectRecord r, PeerId person) => (r.Mine || !IsBlocked(person)) && !Disappearing.IsExpired(r);

    /// <summary>Removes the expired messages (see <see cref="Disappearing"/>) of one conversation, or of all when <paramref name="person"/> is null (at most every 30 s); the chat tells its screen.</summary>
    internal int PurgeExpiredDirect(PeerId? person)
    {
        var gone = person is { } p
            ? _directHistory.PurgeExpired(p.Value, r => MessageKeysOf(r, p))
            : _directHistory.PurgeAllExpired(TimeSpan.FromSeconds(25), r => MessageKeysOf(r, new PeerId(r.Peer)));
        if (gone.Count == 0) return 0;
        ReleasePictureFiles(gone.Select(r => Attachment.TryParse(r.Text, out var a, out _) ? a.Hash : null).OfType<string>().Distinct().ToList());
        ReleaseFileOffers(gone.Select(r => r.Text));
        foreach (var peer in gone.Select(r => r.Peer).Distinct())
            if (IsValidPeerId(peer) && _directChats.TryGetValue(new PeerId(peer), out var chat)) chat.RaiseHistoryChanged();
        return gone.Count;
    }

    /// <summary>
    /// Shows the message of a conversation that the history holds under <paramref name="storeKey"/> (<see cref="DirectHistory.Key"/>, what a search finds it by) as a
    /// caught-up message, and returns the key it goes by on screen (<see cref="ChatMessage.Key"/>, which differs, as it names who sent it). Null when it is not held or not shown (a blocked person's).
    /// </summary>
    internal string? ShowHeldDirect(PeerId person, string storeKey)
    {
        var r = _directHistory.Find(person.Value, storeKey);
        if (r == null || MessageEnvelope.AnnotationTarget(r.Text) != null || !IsShownDirect(r, person)) return null;
        ShowDirect(r, catchUp: true);
        return ChatMessage.KeyOf(r.Mine ? Id : person, r.Id);
    }

    /// <summary>The newest <see cref="InitialHistoryPerChannel"/> messages of a direct chat, oldest first.</summary>
    internal IReadOnlyList<ChatMessage> GetDirectHistory(PeerId person)
    {
        PurgeExpiredDirect(person);
        return GetDirectHistoryUnpurged(person);
    }

    private IReadOnlyList<ChatMessage> GetDirectHistoryUnpurged(PeerId person) =>
        WithDirectEdits(person, _directHistory.Newest(person.Value, InitialHistoryPerChannel).Where(r => IsShownDirect(r, person)).Select(r => (r, FetchingDirect(r, person))).ToList());

    private ChatMessage FetchingDirect(DirectRecord r, PeerId person)
    {
        var shown = ToDirectMessage(r, person);
        AutoFetch(shown, trustedOnly: !r.Mine && !IsAcquaintanceAccount(person));
        return shown;
    }

    /// <summary>Messages of a direct chat before the one with this id (<see cref="ChatMessage.Id"/>), oldest first (see <see cref="GetEarlierHistory"/>).</summary>
    internal HistoryPage GetEarlierDirectHistory(PeerId person, string beforeId, int count)
    {
        PurgeExpiredDirect(person);
        if (_directHistory.FindById(person.Value, beforeId) is not { } at) return new HistoryPage(Array.Empty<ChatMessage>(), false);
        long ts = at.Ts;
        string key = DirectHistory.Key(at);
        var shown = new List<(DirectRecord Record, ChatMessage Message)>();
        for (int round = 0; round < 20; round++)
        {
            var raw = _directHistory.Before(person.Value, ts, key, count);
            foreach (var r in raw) if (IsShownDirect(r, person)) shown.Add((r, FetchingDirect(r, person)));
            if (raw.Count < count) { shown.Reverse(); return new HistoryPage(WithDirectEdits(person, shown), false); }
            ts = raw[^1].Ts;
            key = DirectHistory.Key(raw[^1]);
            if (shown.Count > 0) { shown.Reverse(); return new HistoryPage(WithDirectEdits(person, shown), true); }
        }
        shown.Reverse();
        return new HistoryPage(WithDirectEdits(person, shown), true);
    }

    internal string? DirectNameOf(PeerId person) => _directHistory.LastName(person.Value) is { Length: > 0 } name ? name : null;

    // What a conversation has been read up to is kept as one more setting of the account, so every device agrees.
    internal DateTimeOffset? DirectReadUpTo(PeerId person)
    {
        lock (_acctGate)
            return _acct.TryGetValue(ReadPrefix + person.Value, out var e) && !e.Deleted && long.TryParse(e.Value, out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
    }

    internal void MarkDirectRead(PeerId person)
    {
        var newest = _directHistory.NewestIncoming(person.Value);
        if (newest == 0 || DirectReadUpTo(person) is { } already && already.ToUnixTimeMilliseconds() >= newest) return;
        Stamp(ReadPrefix + person.Value, newest.ToString(), deleted: false);
    }
}
