using Yaparr.Identity;
using Yaparr.Transport;
using Yaparr.Voice;

namespace Yaparr.Chat;

// Voice channels: who is in the channel is a small signed statement that spreads through the room like presence;
// the audio itself goes straight to each person in the channel as unreliable encrypted datagrams.
public sealed partial class ChatNode
{
    private TimeSpan VoiceLifetime => _options.VoiceInterval * 3;

    // A connection that has gone silent still counts as established until the idle timeout (35 seconds), long after the audio stopped. People send
    // at least a ping every ten seconds, so one we have heard nothing from for fourteen is not there.
    // Someone who pings every couple of seconds during a call (see MaintainVoice) is judged by a short silence, though not on one lost ping.
    private const long LiveWithinMs = 14_000, LiveWithinFastMs = 6_000;

    internal bool IsLive(PeerId id) =>
        _peers.TryGetValue(id, out var p) && p.Connection.State == ConnectionState.Established
        && Environment.TickCount64 - p.Connection.LastReceivedAt <= (p.Connection.SendsFastPings ? LiveWithinFastMs : LiveWithinMs);

    /// <summary>Whether the machine has a network connection at all, as the system reports it; false when Wi-Fi drops or the cable is pulled.</summary>
    public static bool NetworkAvailable => System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable();

    internal bool IsConnected(PeerId id) => _peers.TryGetValue(id, out var p) && p.Connection.State == ConnectionState.Established;

    internal VoiceSession JoinVoice(ChatRoom room, string channel)
    {
        channel = string.IsNullOrEmpty(channel) ? RoomChannels.DefaultVoice : channel;
        if (FindChannel(room, channel) is not { Kind: ChannelKind.Voice }) throw new InvalidOperationException("There is no such voice channel in this room.");
        // Moving to another voice channel leaves the one you are in.
        room.ActiveVoice?.Dispose();
        var session = new VoiceSession(this, room, channel);
        room.ActiveVoice = session;
        session.SpeakingChanged += (_, _) => PublishCallFeed(room);
        room.SelfMuted = room.SelfDeafened = false;
        PublishVoiceState(room, active: true, muted: false, deafened: false);
        TellDevicesYouJoinedVoice(room);
        PublishCallFeed(room);
        session.RosterChanged(ActiveVoiceOthers(room));
        FetchMissingSounds(room);
        return session;
    }

    // You are one person in a voice channel, however many devices you have: the others hear of it and leave (see OnVoiceTakeover).
    // The time of the join goes along, so a device that was not connected then and meets this one later can tell which of the two joined last: that one stays.
    private void TellDevicesYouJoinedVoice(ChatRoom room)
    {
        foreach (var sibling in _peers.Values.Where(IsSibling))
            TellDeviceYouAreInVoice(sibling, room);
    }

    private void TellDeviceYouAreInVoice(PeerState sibling, ChatRoom room)
    {
        if (room.ActiveVoice is not { } session || sibling.Connection.SessionId == null) return;
        Send(sibling.Connection, new Wire { Type = Wire.Takeover, Room = RefTo(room, sibling), Ts = session.JoinedAtUnixMs });
    }

    // A device of yours that was off or out of reach when this one joined voice has just connected: it may still be in the call, so say so (the one that joined last stays).
    private void TellNewDeviceAboutVoice(PeerState sibling)
    {
        foreach (var room in _rooms.Values.Where(r => r.ActiveVoice != null).ToArray()) TellDeviceYouAreInVoice(sibling, room);
    }

    private void OnVoiceTakeover(PeerState sibling, ChatRoom room, long joinedAt)
    {
        var session = room.ActiveVoice;
        if (session == null) return;
        // Joined clearly after the other one (it only just heard of it): this device stays. Clearly before: it leaves.
        // Within a moment of each other (or an older device that sends no time), each told the other: the one with the lower id stays, whatever the clocks say.
        long mine = session.JoinedAtUnixMs;
        bool close = joinedAt <= 0 || Math.Abs(mine - joinedAt) < 1500;
        if (close ? string.CompareOrdinal(Id.Value, sibling.Id.Value) < 0 : mine > joinedAt) return;
        _options.Log?.Invoke($"you joined voice in '{room.Name}' on another of your devices ({sibling.Id.Short}); leaving it here");
        session.Leave();
        room.RaiseVoiceTakenOver(sibling.Id);
    }

    internal void EndVoice(ChatRoom room, VoiceSession session)
    {
        if (!ReferenceEquals(room.ActiveVoice, session)) return;
        room.ActiveVoice = null;
        LeaveVoiceGroups(room);
        PublishVoiceState(room, active: false, muted: false, deafened: false, channel: session.ChannelId);
        PublishCallFeed(room, ended: true);
    }

    internal void PublishVoiceState(ChatRoom room, bool active, bool muted, bool deafened, bool raise = true, string? channel = null)
    {
        room.SelfMuted = muted;
        room.SelfDeafened = deafened;
        var state = OwnSigned(room.Key, SignedVoice.Create(_identity, room.Key, DisplayName, NextTimestamp(), active, muted, deafened, channel ?? room.ActiveVoice?.ChannelId) with { Up = RelayHint() });
        room.LastVoiceAt = room.OwnVoiceAt = Environment.TickCount64;
        room.OwnVoice = active ? state : null;
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire { Type = Wire.Voice, Room = RefTo(room, member), Vox = new[] { state } });
        if (raise) room.RaiseVoiceChanged();
    }

    private void SendVoiceStateTo(ChatRoom room, PeerState peer)
    {
        // Most who connect, or connect again, have heard of everyone in the call already, so they are told who is in it and asked what they lack.
        if (peer.TakesVoiceBeats)
        {
            var have = new List<string>();
            if (room.ActiveVoice != null && room.OwnVoice is { } mine) have.Add($"{mine.From}:{mine.Ts}");
            long since = Environment.TickCount64 - (long)VoiceLifetime.TotalMilliseconds;
            lock (room.IndirectGate)
                have.AddRange(room.Voice.Values.Where(e => e.State.Active && e.SeenAt >= since && e.State.From != peer.Id.Value).Take(15).Select(e => $"{e.State.From}:{e.State.Ts}"));
            if (have.Count > 0) Send(peer.Connection, new Wire { Type = Wire.VoiceHave, Room = RefTo(room, peer), Have = have.ToArray() });
            return;
        }
        var states = new List<StoredVoice>();
        // The same statement everyone else has, so that the short ones that follow it mean the same to this person.
        if (room.ActiveVoice != null && room.OwnVoice is { } own) states.Add(own);
        long cutoff = Environment.TickCount64 - (long)VoiceLifetime.TotalMilliseconds;
        lock (room.IndirectGate)
            states.AddRange(room.Voice.Values.Where(e => e.State.Active && e.SeenAt >= cutoff && e.State.From != peer.Id.Value).Take(15).Select(e => e.State));
        if (states.Count > 0)
            Send(peer.Connection, new Wire { Type = Wire.Voice, Room = RefTo(room, peer), Vox = states.ToArray() });
    }

    private void OnVoiceState(PeerState peer, ChatRoom room, StoredVoice[] states, IReadOnlyDictionary<string, byte[]> keys)
    {
        bool changed = false, newKeys = false;
        foreach (var sent in states.Take(16))
        {
            var s = sent with { Pq = SignedMessage.Trimmed(sent.Pq) };
            if (!IsValidPeerId(s.From) || s.From == Id.Value || IsBannedIn(room, new PeerId(s.From)) || !SignedVoice.Verify(s, room.Key)) continue;
            if (s.Up is < 0 or > 255) continue;
            var id = new PeerId(s.From);
            // A state from before the owner kicked this person from voice (still travelling through the room) does not put them back; a newer one does.
            if (IsVoiceStateKicked(room, id, s.Ts)) continue;
            // Before the post-quantum signature is checked: most of what is passed on has been heard already.
            lock (room.IndirectGate)
                if (room.Voice.TryGetValue(id, out var held) && Stale(held.State.Ts, held.State.Pq, s.Ts, s.Pq))
                {
                    if (held.State.Ts == s.Ts) NoteHolder(room, "vox", s.From, s.Ts, peer.Id.Value);
                    continue;
                }
            var author = AuthorOfDevice(s.From);
            if (!TakesStatePq(author, SignedVoice.PqPayload(room.Key, s), s.Pq, keys)) continue;
            lock (room.IndirectGate)
            {
                if (room.Voice.TryGetValue(id, out var old) && Stale(old.State.Ts, old.State.Pq, s.Ts, s.Pq)) continue;
                if (room.Voice.Count >= 200 && !room.Voice.ContainsKey(id)) continue;
                room.Voice[id] = new VoiceEntry(s, Environment.TickCount64);
            }
            changed = true;
            newKeys |= KeepPqKeys(author, s.Pq, keys);
            RelayOnce(peer, room, "vox", s.From, s.Ts, reference => new Wire { Type = Wire.Voice, Room = reference, Vox = new[] { s } });
        }
        if (newKeys) SavePqKeys();
        if (changed) VoiceRosterChanged(room);
    }

    // A voice state and its post-quantum signature are about 5 KB, and the key that checks it another 2.6 KB. States are repeated every few
    // seconds and passed on by members, so sending the key with every one was a third or more of what a member of a large call uploaded.

    /// <summary>How long a key that went over a connection beside a voice state is left out. It goes again in case the first one was not kept.</summary>
    private const long VoiceKeyAgainAfterMs = 30_000;

    private static IEnumerable<PqSignature[]?> VoiceSignaturesNeedingKeys(PeerState peer, Wire wire)
    {
        long now = Environment.TickCount64;
        return (wire.Vox ?? Array.Empty<StoredVoice>())
            .Select(v => v.Pq?.Where(s => s?.K is { } hash && peer.TakeKeyForVoice(hash, now, VoiceKeyAgainAfterMs)).ToArray())
            .ToArray();
    }

    private void VoiceRosterChanged(ChatRoom room)
    {
        room.RaiseVoiceChanged();
        RefreshOtherDeviceCall(room);
        room.ActiveVoice?.RosterChanged(ActiveVoiceOthers(room));
    }

    private void MaintainVoice(ChatRoom room, long now)
    {
        MaintainVoiceTree(room, now);
        MaintainCompanion(room, now);
        // In a call everyone pings the others every couple of seconds, so that a person who drops is noticed in a few seconds; a connection
        // otherwise pings once in ten, and a muted person who says nothing sends nothing else.
        if (room.ActiveVoice != null)
            foreach (var id in ActiveVoiceOthers(room))
                if (_peers.TryGetValue(id, out var voicePeer)) voicePeer.Connection.SendPing();
        if (room.ActiveVoice is { } session && now - room.LastVoiceAt >= _options.VoiceInterval.TotalMilliseconds)
            RepeatVoiceState(room, session, now);

        long stale = now - (long)VoiceLifetime.TotalMilliseconds;
        bool removed;
        lock (room.IndirectGate)
        {
            var old = room.Voice.Where(kv => kv.Value.SeenAt < stale || !kv.Value.State.Active).Select(kv => kv.Key).ToList();
            foreach (var id in old) room.Voice.Remove(id);
            removed = old.Count > 0;
        }
        if (removed) VoiceRosterChanged(room);
    }

    // The people in the voice channel we are in, which is the only one whose audio we send to or play. Someone who is deafened hears nothing,
    // so sending to them is a waste; they are still part of the channel (we stay connected to them for when they listen again).
    private List<PeerId> ActiveVoiceOthers(ChatRoom room, bool includeDeafened = true)
    {
        long cutoff = Environment.TickCount64 - (long)VoiceLifetime.TotalMilliseconds;
        string channel = room.ActiveVoice?.ChannelId ?? RoomChannels.DefaultVoice;
        lock (room.IndirectGate)
            return room.Voice.Where(kv => kv.Value.State.Active && kv.Value.SeenAt >= cutoff && !IsBlocked(kv.Key)
                                          && (includeDeafened || !kv.Value.State.Deafened)
                                          && (kv.Value.State.Chan ?? RoomChannels.DefaultVoice) == channel).Select(kv => kv.Key).ToList();
    }

    /// <summary>
    /// Who is in the voice channel you are in and whom you cannot reach right now. In a big call the audio goes through a tree, so being
    /// attached to it reaches everyone; otherwise it is a connection to each person.
    /// </summary>
    internal VoiceReach GetVoiceReach(ChatRoom room)
    {
        if (room.ActiveVoice == null) return new VoiceReach(0, Array.Empty<PeerId>());
        var others = ActiveVoiceOthers(room);
        if (AttachedVoiceGroup(room) != null) return new VoiceReach(others.Count, Array.Empty<PeerId>());
        return new VoiceReach(others.Count, others.Where(id => !IsLive(id)).ToList());
    }

    /// <summary>
    /// The voice channel another device of this account is in, as far as this device has heard (they announce it to the room like anyone
    /// in a call), or null when none is. This device's own call does not count.
    /// </summary>
    internal string? ChannelOfMyOtherDevice(ChatRoom room)
    {
        long cutoff = Environment.TickCount64 - (long)VoiceLifetime.TotalMilliseconds;
        lock (room.IndirectGate)
            return room.Voice.Where(kv => kv.Value.State.Active && kv.Value.SeenAt >= cutoff && kv.Key != Id && IsMyDevice(kv.Key))
                .OrderBy(kv => kv.Key.Value, StringComparer.Ordinal)
                .Select(kv => kv.Value.State.Chan ?? RoomChannels.DefaultVoice).FirstOrDefault();
    }

    internal IReadOnlyList<VoiceParticipant> GetVoiceParticipants(ChatRoom room)
    {
        var result = new List<VoiceParticipant>();
        if (room.ActiveVoice != null)
            result.Add(new VoiceParticipant(new PeerInfo(Id, DisplayName, null, AccountId: AccountId), room.SelfMuted, room.SelfDeafened, IsSelf: true, room.ActiveVoice.ChannelId));
        long cutoff = Environment.TickCount64 - (long)VoiceLifetime.TotalMilliseconds;
        lock (room.IndirectGate)
            foreach (var (id, entry) in room.Voice.Where(kv => kv.Value.State.Active && kv.Value.SeenAt >= cutoff && !IsBlocked(kv.Key)).OrderBy(kv => kv.Value.State.Name))
            {
                var info = _peers.TryGetValue(id, out var p) ? p.Info : new PeerInfo(id, entry.State.Name, null, IsRelayed: true, AccountId: AccountOf(id));
                result.Add(new VoiceParticipant(info with { DisplayName = entry.State.Name }, entry.State.Muted, entry.State.Deafened, IsSelf: false, entry.State.Chan ?? RoomChannels.DefaultVoice));
            }
        return result;
    }

    /// <summary>Set to false to stand in for a version that does not take two voice frames in a packet (tests). Before connecting.</summary>
    internal bool PairedVoice { get; set; } = true;

    /// <summary>
    /// Whether a voice packet may carry two frames: everyone it is for takes that. Straight to each person, those are people whose hello we have heard. Along the tree of
    /// a big channel some are not, and then it has to be said of them by someone who has (in their links); not known counts as no. Whoever passes a packet on does not
    /// look inside, so those are not asked, but in a tree they are in the call too.
    /// </summary>
    internal bool VoiceMayPair(ChatRoom room)
    {
        if (!PairedVoice) return false;
        bool tree = AttachedVoiceGroup(room) != null;
        foreach (var id in ActiveVoiceOthers(room, includeDeafened: tree))
        {
            if (_peers.TryGetValue(id, out var peer)) { if (!peer.TakesVoicePairs) return false; }
            else if (tree && !room.MemberStates.Values.Any(m => m.LinkTakesVoicePairs(room.Key, id.Value))) return false;
        }
        return true;
    }

    internal void SendVoicePacket(ChatRoom room, ReadOnlySpan<byte> packet)
    {
        // In a big channel the audio goes up the tree, which passes it on; until we are in it, straight to each person.
        if (AttachedVoiceGroup(room) is { } tree)
        {
            try { PublishMedia(tree, packet, isKey: false); return; }
            catch (ArgumentException) { return; }
        }
        foreach (var id in ActiveVoiceOthers(room, includeDeafened: false))
        {
            if (!_peers.TryGetValue(id, out var peer) || peer.Connection.State != ConnectionState.Established) continue;
            try { peer.Connection.SendUnreliable(ChannelIds.Voice, packet); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
        }
    }

    private long _voiceOverLimit;

    /// <summary>How many voice packets have been dropped as over a peer's limit (for tests and the diagnostics).</summary>
    internal long VoicePacketsOverLimit => Interlocked.Read(ref _voiceOverLimit);

    private void OnVoiceData(PeerConnection conn, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        if (reliable || conn.RemoteId is not { } from || IsBlocked(from)) return;
        if (_peers.TryGetValue(from, out var peer) && !peer.Voice(_options.Limits).TryTake())
        {
            Interlocked.Increment(ref _voiceOverLimit);
            if (!peer.VoiceOverLogged) { peer.VoiceOverLogged = true; _options.Log?.Invoke($"{from.Short} sends voice faster than anyone speaks; dropping what is over the limit"); }
            return;
        }
        foreach (var room in _rooms.Values)
        {
            var session = room.ActiveVoice;
            if (session == null) continue;
            bool known = room.MemberStates.ContainsKey(from);
            if (!known) lock (room.IndirectGate) known = room.Voice.ContainsKey(from);
            if (known) session.OnPacket(from, data.Span);
        }
    }
}
