using Yaparr.Identity;
using Yaparr.Voice;

namespace Yaparr.Chat;

// A voice statement is about 5 KB with its post-quantum signature, and saying it again every few seconds to everyone was most of what a member
// of a large call uploaded. While nothing changes, and everyone in the room takes it, a short "still as I said" goes instead. The full statement
// still goes when something changes, to someone who connects or asks, and every couple of minutes.
public sealed partial class ChatNode
{
    private static readonly TimeSpan LongestBetweenFullVoiceStates = TimeSpan.FromMinutes(2);
    private const long AskVoiceStateAgainMs = 5_000;

    /// <summary>Set to false to stand in for a version that does not take the short statements (tests). Before joining a room.</summary>
    internal bool ShortVoiceStates { get; set; } = true;

    private long _voiceBeatsSent;

    /// <summary>How many times this node has said "still in the call" in short instead of its full state (for tests).</summary>
    internal long VoiceBeatsSent => Interlocked.Read(ref _voiceBeatsSent);

    private long _voiceStatesAsked;

    /// <summary>How many times this node has asked for a full state it lacked (for tests).</summary>
    internal long VoiceStatesAsked => Interlocked.Read(ref _voiceStatesAsked);

    private void RepeatVoiceState(ChatRoom room, VoiceSession session, long now)
    {
        var own = room.OwnVoice;
        var every = TimeSpan.FromTicks(Math.Min(LongestBetweenFullVoiceStates.Ticks, _options.VoiceInterval.Ticks * 12));
        bool unchanged = own is { Active: true } && DisplayName.StartsWith(own.Name, StringComparison.Ordinal) && own.Name.Length == Math.Min(DisplayName.Length, 64)
                         && own.Muted == room.SelfMuted && own.Deafened == room.SelfDeafened && (own.Chan ?? RoomChannels.DefaultVoice) == session.ChannelId;
        if (!unchanged || now - room.OwnVoiceAt >= (long)every.TotalMilliseconds || !EveryoneTakesVoiceBeats(room))
        {
            PublishVoiceState(room, active: true, room.SelfMuted, room.SelfDeafened, raise: false);
            return;
        }
        var beat = SignedVoiceBeat.Create(_identity, room.Key, own!.Ts, NextTimestamp(), RelayHint());
        room.LastVoiceAt = now;
        foreach (var member in room.MemberStates.Values)
            if (member.TakesVoiceBeats) Send(member.Connection, new Wire { Type = Wire.VoiceBeat, Room = RefTo(room, member), Beats = new[] { beat } });
        Interlocked.Increment(ref _voiceBeatsSent);
    }

    // Someone on a version that does not take them would see us leave. We know this of those we are connected to and, from their links, of
    // the others: a member only listed by someone on an older version counts as older too.
    private bool EveryoneTakesVoiceBeats(ChatRoom room)
    {
        var members = room.MemberStates.Values.ToArray();
        foreach (var member in members)
        {
            if (_cloudDevices.ContainsKey(member.Id.Value)) continue;   // a cloud server shows nobody a call
            if (!member.TakesVoiceBeats) return false;
            foreach (var id in member.Links(room.Key).Keys)
                if (id != Id.Value && !_cloudDevices.ContainsKey(id) && !room.MemberStates.ContainsKey(new PeerId(id)) && !member.LinkTakesVoiceBeats(room.Key, id))
                    return false;
        }
        return true;
    }

    private void OnVoiceBeats(PeerState peer, ChatRoom room, StoredVoiceBeat[] beats)
    {
        List<string>? missing = null;
        foreach (var beat in beats.Take(16))
        {
            if (beat?.From is null || !IsValidPeerId(beat.From) || beat.From == Id.Value || beat.Up is < 0 or > 255) continue;
            var id = new PeerId(beat.From);
            if (IsBannedIn(room, id)) continue;
            long now = Environment.TickCount64;
            VoiceEntry? held;
            (long Beat, long AskedAt) seen;
            lock (room.IndirectGate)
            {
                room.Voice.TryGetValue(id, out held);
                room.VoiceBeats.TryGetValue(id, out seen);
                if (held == null || held.State.Ts < beat.Of)
                {
                    // We never got the statement it speaks of: ask whoever brought this for it.
                    if (now - seen.AskedAt < AskVoiceStateAgainMs || room.VoiceBeats.Count >= 200 && !room.VoiceBeats.ContainsKey(id)) continue;
                    room.VoiceBeats[id] = (seen.Beat, now);
                    (missing ??= new()).Add(beat.From);
                    continue;
                }
            }
            if (beat.Ts == seen.Beat) NoteHolder(room, "vbeat", beat.From, beat.Ts, peer.Id.Value);
            if (held.State.Ts != beat.Of || !held.State.Active || beat.Ts <= seen.Beat || !SignedVoiceBeat.Verify(beat, room.Key, held.State.Pub)) continue;
            lock (room.IndirectGate)
            {
                if (!room.Voice.TryGetValue(id, out var current) || current.State.Ts != beat.Of) continue;
                if (room.VoiceBeats.TryGetValue(id, out var latest) && beat.Ts <= latest.Beat) continue;
                room.Voice[id] = new VoiceEntry(current.State with { Up = beat.Up }, now);
                room.VoiceBeats[id] = (beat.Ts, latest.AskedAt);
            }
            RelayOnce(peer, room, "vbeat", beat.From, beat.Ts, reference => new Wire { Type = Wire.VoiceBeat, Room = reference, Beats = new[] { beat } }, member => member.TakesVoiceBeats);
        }
        if (missing == null) return;
        Interlocked.Increment(ref _voiceStatesAsked);
        Send(peer.Connection, new Wire { Type = Wire.VoiceAsk, Room = RefTo(room, peer), Have = missing.ToArray() });
    }

    private void OnVoiceHave(PeerState peer, ChatRoom room, string[] have)
    {
        List<string>? missing = null;
        long now = Environment.TickCount64;
        foreach (var entry in have.Take(16))
        {
            int colon = entry?.IndexOf(':') ?? -1;
            if (colon != 64 || !IsValidPeerId(entry![..colon]) || !long.TryParse(entry.AsSpan(colon + 1), out long ts)) continue;
            var from = entry[..colon];
            if (from == Id.Value || IsBannedIn(room, new PeerId(from))) continue;
            var id = new PeerId(from);
            lock (room.IndirectGate)
            {
                if (room.Voice.TryGetValue(id, out var held) && held.State.Ts >= ts) continue;
                room.VoiceBeats.TryGetValue(id, out var seen);
                if (now - seen.AskedAt < AskVoiceStateAgainMs || room.VoiceBeats.Count >= 200 && !room.VoiceBeats.ContainsKey(id)) continue;
                room.VoiceBeats[id] = (seen.Beat, now);
            }
            (missing ??= new()).Add(from);
        }
        if (missing == null) return;
        Interlocked.Increment(ref _voiceStatesAsked);
        Send(peer.Connection, new Wire { Type = Wire.VoiceAsk, Room = RefTo(room, peer), Have = missing.ToArray() });
    }

    private void OnVoiceAsk(PeerState peer, ChatRoom room, string[] who)
    {
        var states = new List<StoredVoice>();
        foreach (var from in who.Take(16))
        {
            if (from is null || !IsValidPeerId(from)) continue;
            if (from == Id.Value) { if (room.ActiveVoice != null && room.OwnVoice is { } own) states.Add(own); continue; }
            lock (room.IndirectGate)
                if (room.Voice.TryGetValue(new PeerId(from), out var entry) && entry.State.Active) states.Add(entry.State);
        }
        if (states.Count > 0) Send(peer.Connection, new Wire { Type = Wire.Voice, Room = RefTo(room, peer), Vox = states.ToArray() });
    }
}
