using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

/// <summary>A call held by another device of the same account, as far as this device knows. <paramref name="CanMirror"/> is whether that device is connected and can show us who is speaking.</summary>
/// <param name="CanControl">That device takes orders for its call (<see cref="ChatRoom.ControlOtherDeviceCallAsync"/>); whether the person allows it is only known by asking.</param>
/// <param name="PushToTalk">The device is set to push-to-talk (as of its last feed, so only known when <paramref name="Live"/>), so a hold ordered from here would be heard.</param>
/// <param name="Relayed">The connection to that device goes through another device, so what is ordered may be a little late.</param>
/// <param name="Live">The device has said who is speaking recently, so <see cref="ChatRoom.OtherDeviceSpeaking"/> can be believed (it needs <see cref="ChatRoom.WatchOtherDeviceCall"/> on).</param>
public sealed record OtherDeviceCall(PeerId Device, string Channel, bool CanMirror, bool Live, bool CanControl = false, bool PushToTalk = false, bool Relayed = false);

/// <summary>What a sibling last showed of the call it holds in a room: the voice channel, who was speaking (device ids) and when it was said.</summary>
internal sealed record CallFeed(string Channel, IReadOnlyList<PeerId> Speaking, long At, bool PushToTalk = false, IReadOnlyDictionary<PeerId, PersonMix>? Mix = null);

/// <summary>How a person is made louder or quieter for a device, in percent (100 is as received), and whether that device has silenced them for itself.</summary>
public sealed record PersonMix(int Percent, bool Silenced);

// Companion mode, stage 1 (docs/companion-mode.md): another device of yours, a phone, shows a call that the computer is in. Who is in the call and who is muted already reaches
// every device of the room, as the signed voice announcements; what no other device can know is who is speaking, since that comes from the audio of the device in the call. So a
// device that wants to show the call asks the one that holds it (`vwatch`) and is sent who is speaking (`vfeed`). Both go only between devices of one account (the
// connection's certificate says which), are not saved, and are not sent unless asked for in the last 90 seconds.
public sealed partial class ChatNode
{
    // How long a request to watch counts without being made again; how often a watcher asks again; how often the speakers are said again (a snapshot, so a lost one
    // heals); and how long a snapshot counts without a newer one.
    private const long WatchFreshMs = 90_000, WatchRefreshMs = 30_000, FeedRefreshMs = 5_000;

    /// <summary>How long what a device said about who is speaking counts without a newer one (a test makes it short).</summary>
    internal long FeedFreshMs { get; set; } = 15_000;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _watchedRooms = new();

    /// <summary>Starts or stops asking the devices of this account that hold a call in <paramref name="room"/> for who is speaking in it.</summary>
    internal void WatchOtherDeviceCall(ChatRoom room, bool on)
    {
        if (on) _watchedRooms[room.Key] = true;
        else
        {
            _watchedRooms.TryRemove(room.Key, out _);
            foreach (var p in _peers.Values.Where(IsSibling)) p.CallFeeds.TryRemove(room.Key, out _);
        }
        room.LastWatchAt = Environment.TickCount64;
        foreach (var sibling in _peers.Values.Where(IsSibling)) SendWatch(sibling, room, on);
        RefreshOtherDeviceCall(room);
    }

    private void SendWatch(PeerState sibling, ChatRoom room, bool on) =>
        Send(sibling.Connection, new Wire { Type = Wire.VoiceWatch, Room = RefTo(room, sibling), On = on });

    // A device that has only just met us does not know what we are watching.
    private void SendWatches(PeerState sibling)
    {
        foreach (var room in _rooms.Values)
            if (_watchedRooms.ContainsKey(room.Key)) SendWatch(sibling, room, true);
    }

    // ---- the device that holds the call ---------------------------------------------------------

    private void OnVoiceWatch(PeerState peer, ChatRoom room, bool on)
    {
        if (!on)
        {
            peer.WatchingOurCall.TryRemove(room.Key, out _);
            // A screen that stops showing the call has no button held on it any more.
            room.ActiveVoice?.ReleaseRemotePushToTalk();
            return;
        }
        // Remembered even while this device is not in a call, so that the watcher sees the call as soon as one starts.
        peer.WatchingOurCall[room.Key] = Environment.TickCount64;
        if (room.ActiveVoice != null) SendCallFeed(peer, room, ended: false);
    }

    private static bool Watching(PeerState sibling, ChatRoom room) =>
        sibling.WatchingOurCall.TryGetValue(room.Key, out var at) && Environment.TickCount64 - at <= WatchFreshMs;

    /// <summary>Tells the devices watching this call who is speaking now (or that the call has ended). Cheap when nobody is watching.</summary>
    internal void PublishCallFeed(ChatRoom room, bool ended = false)
    {
        room.LastFeedAt = Environment.TickCount64;
        foreach (var sibling in _peers.Values)
            if (IsSibling(sibling) && Watching(sibling, room)) SendCallFeed(sibling, room, ended);
    }

    private void SendCallFeed(PeerState sibling, ChatRoom room, bool ended)
    {
        var session = room.ActiveVoice;
        var speaking = ended || session == null ? Array.Empty<string>() : FeedSpeakers(session.Speaking, session.IsSending, Id);
        Send(sibling.Connection, new Wire
        {
            Type = Wire.VoiceFeed,
            Room = RefTo(room, sibling),
            Text = ended || session == null ? "" : session.ChannelId,
            Have = speaking,
            Ptt = !ended && session != null && session.Activation == Yaparr.Voice.VoiceActivation.PushToTalk,
            Mix = ended || session == null ? null : FeedMix(session.Mix),
        });
    }

    /// <summary>The people set apart from the default, as said in the feed: <c>id|percent|m</c>, <c>m</c> for silenced. At most 64.</summary>
    internal static string[] FeedMix(IEnumerable<(PeerId Peer, float Gain, bool LocalMute)> mix) =>
        mix.Take(64).Select(m => $"{m.Peer.Value}|{(int)Math.Round(m.Gain * 100)}{(m.LocalMute ? "|m" : "")}").ToArray();

    private static Dictionary<PeerId, PersonMix> ReadMix(string[]? text)
    {
        var mix = new Dictionary<PeerId, PersonMix>();
        foreach (var entry in (text ?? Array.Empty<string>()).Take(64))
        {
            var parts = entry.Split('|');
            if (parts.Length is < 2 or > 3 || parts[0].Length > 128 || !IsValidPeerId(parts[0]) || !int.TryParse(parts[1], out var percent)) continue;
            mix[new PeerId(parts[0])] = new PersonMix(Math.Clamp(percent, 0, 200), parts.Length == 3 && parts[2] == "m");
        }
        return mix;
    }

    /// <summary>The ids said to be speaking: the others who are, and this device when its own microphone is being sent. At most 64, each once.</summary>
    internal static string[] FeedSpeakers(IEnumerable<PeerId> others, bool selfSending, PeerId self)
    {
        var ids = others.Select(id => id.Value);
        if (selfSending) ids = ids.Append(self.Value);
        return ids.Distinct().Take(64).ToArray();
    }

    // ---- the device that shows it ---------------------------------------------------------------

    private void OnVoiceFeed(PeerState peer, ChatRoom room, string channel, string[]? speaking, bool pushToTalk, string[]? mix)
    {
        if (channel.Length > 64) return;
        // Only what we asked for.
        if (!_watchedRooms.ContainsKey(room.Key)) return;
        if (channel.Length == 0) peer.CallFeeds.TryRemove(room.Key, out _);
        else
        {
            var ids = new List<PeerId>();
            foreach (var text in (speaking ?? Array.Empty<string>()).Take(64))
                if (text.Length <= 128 && IsValidPeerId(text)) ids.Add(new PeerId(text));
            peer.CallFeeds[room.Key] = new CallFeed(channel, ids, Environment.TickCount64, pushToTalk, ReadMix(mix));
        }
        RefreshOtherDeviceCall(room);
    }

    /// <summary>Who the device that holds our call says is speaking (empty when there is no such call, or what it said is too old).</summary>
    internal IReadOnlyList<PeerId> OtherDeviceSpeaking(ChatRoom room)
    {
        long cutoff = Environment.TickCount64 - FeedFreshMs;
        var speaking = new List<PeerId>();
        foreach (var peer in _peers.Values)
            if (IsSibling(peer) && peer.CallFeeds.TryGetValue(room.Key, out var feed) && feed.At >= cutoff) speaking.AddRange(feed.Speaking);
        return speaking.Distinct().ToList();
    }

    /// <summary>How the device that holds our call has set people apart from the default, from its last feed (empty when it is too old).</summary>
    internal IReadOnlyDictionary<PeerId, PersonMix> OtherDeviceMix(ChatRoom room)
    {
        long cutoff = Environment.TickCount64 - FeedFreshMs;
        foreach (var peer in _peers.Values)
            if (IsSibling(peer) && peer.CallFeeds.TryGetValue(room.Key, out var feed) && feed.At >= cutoff && feed.Mix != null) return feed.Mix;
        return new Dictionary<PeerId, PersonMix>();
    }

    /// <summary>The call another device of this account holds in the room, or null when none does.</summary>
    internal OtherDeviceCall? GetOtherDeviceCall(ChatRoom room)
    {
        long cutoff = Environment.TickCount64 - (long)VoiceLifetime.TotalMilliseconds;
        KeyValuePair<PeerId, VoiceEntry>? found;
        lock (room.IndirectGate)
            found = room.Voice.Where(kv => kv.Value.State.Active && kv.Value.SeenAt >= cutoff && kv.Key != Id && IsMyDevice(kv.Key))
                .OrderBy(kv => kv.Key.Value, StringComparer.Ordinal).Select(kv => (KeyValuePair<PeerId, VoiceEntry>?)kv).FirstOrDefault();
        if (found is not { } call) return null;
        bool mirror = _peers.TryGetValue(call.Key, out var peer) && peer.Companion && peer.Connection.State == ConnectionState.Established;
        bool live = mirror && peer!.CallFeeds.TryGetValue(room.Key, out var feed) && feed.At >= Environment.TickCount64 - FeedFreshMs;
        bool control = peer is { Controllable: true } && peer.Connection.State == ConnectionState.Established;
        bool talk = live && peer!.CallFeeds.TryGetValue(room.Key, out var seen) && seen.PushToTalk;
        return new OtherDeviceCall(call.Key, call.Value.State.Chan ?? RoomChannels.DefaultVoice, mirror, live, control, talk, peer?.Connection.IsRelayed == true);
    }

    // Raises the room's event when what is shown of the other device's call has changed since it was last raised.
    private void RefreshOtherDeviceCall(ChatRoom room)
    {
        var call = GetOtherDeviceCall(room);
        var key = (call == null ? "" : call.Channel + "|" + call.CanMirror + "|" + call.Live + "|" + call.CanControl + "|" + call.PushToTalk + "|" + call.Relayed + "|" + string.Join(",", OtherDeviceMix(room).OrderBy(m => m.Key.Value, StringComparer.Ordinal).Select(m => m.Key.Value + "=" + m.Value.Percent + m.Value.Silenced))) + "#" + string.Join(",", OtherDeviceSpeaking(room).Select(p => p.Value).Order(StringComparer.Ordinal));
        string previous;
        lock (room.IndirectGate) { previous = room.LastOtherDeviceCall; room.LastOtherDeviceCall = key; }
        if (previous != key) room.RaiseOtherDeviceCallChanged();
    }

    // Called every couple of seconds for each room.
    private void MaintainCompanion(ChatRoom room, long now)
    {
        if (room.ActiveVoice != null && now - room.LastFeedAt >= FeedRefreshMs) PublishCallFeed(room);
        if (_watchedRooms.ContainsKey(room.Key))
        {
            if (now - room.LastWatchAt >= WatchRefreshMs)
            {
                room.LastWatchAt = now;
                foreach (var sibling in _peers.Values.Where(IsSibling)) SendWatch(sibling, room, true);
            }
            // What a device said a while ago, or a device that has gone, no longer counts.
            RefreshOtherDeviceCall(room);
        }
    }

    // ---- for tests ------------------------------------------------------------------------------

    /// <summary>How many devices of this account are watching the call in <paramref name="room"/> now.</summary>
    internal int WatchersOf(ChatRoom room) => _peers.Values.Count(p => IsSibling(p) && Watching(p, room));

    /// <summary>Sends <paramref name="wire"/> to one connected peer as it is, with the room reference filled in when <c>Room</c> is empty.</summary>
    internal void SendWireForTest(PeerId to, ChatRoom room, Wire wire)
    {
        if (!_peers.TryGetValue(to, out var peer)) throw new InvalidOperationException("not connected to that peer");
        if (string.IsNullOrEmpty(wire.Room)) wire.Room = RefTo(room, peer);
        Send(peer.Connection, wire);
    }
}
