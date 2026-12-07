using System.Collections.Concurrent;
using Yaparr.Identity;

namespace Yaparr.Chat;

// Typing indicators. A tiny beacon on the connections that are already there: not signed, never stored, never passed on (only those directly connected to
// the typist hear it, which is also why it cannot be forged by anyone who is not one of them), and gone after about five seconds. Only direct chats and rooms
// of up to TypingMaxMembers people have it, since presence traffic already grows with the size of a room. With the setting off a device neither sends nor shows it.
public sealed partial class ChatNode
{
    /// <summary>How long a beacon counts, and so how long "is typing" stays after the last one.</summary>
    public static readonly TimeSpan TypingLifetime = TimeSpan.FromSeconds(5);

    /// <summary>How often a beacon is sent for the same room or chat while someone keeps typing.</summary>
    public static readonly TimeSpan TypingSendInterval = TimeSpan.FromSeconds(3);

    /// <summary>The most members (you included) a room can have and still show typing.</summary>
    public const int TypingMaxMembers = 25;

    private volatile bool _typingIndicators;
    private readonly ConcurrentDictionary<string, long> _typingSentAt = new();

    /// <summary>Whether typing is sent and shown. When off, you neither send it nor see it (what others sent is dropped, and what is showing is cleared).</summary>
    public bool TypingIndicators
    {
        get => _typingIndicators;
        set
        {
            if (_typingIndicators == value) return;
            _typingIndicators = value;
            if (value) return;
            _typingSentAt.Clear();
            foreach (var room in _rooms.Values)
                if (!room.TypingUntil.IsEmpty) { room.TypingUntil.Clear(); room.RaiseTypingChanged(); }
            foreach (var chat in _directChats.Values)
                if (Interlocked.Exchange(ref chat.TypingUntil, 0) != 0) chat.RaiseTypingChanged();
        }
    }

    private int _typingBeaconsSent;

    /// <summary>How many typing beacons were sent (counting each room or chat once, however many connections it went to). For tests.</summary>
    internal int TypingBeaconsSentForTests => Volatile.Read(ref _typingBeaconsSent);

    private bool TypingAllowed(ChatRoom room) => _typingIndicators && room.Members.Count + 1 <= TypingMaxMembers;

    /// <summary>True when a beacon may be sent now for this key, and notes that it was.</summary>
    private bool TypingDue(string key)
    {
        long now = Environment.TickCount64;
        bool due = false;
        _typingSentAt.AddOrUpdate(key, _ => { due = true; return now; },
            (_, last) => { due = now - last >= TypingSendInterval.TotalMilliseconds; return due ? now : last; });
        return due;
    }

    internal void SendTypingToRoom(ChatRoom room)
    {
        if (!TypingAllowed(room) || !TypingDue("r:" + room.Key)) return;
        Interlocked.Increment(ref _typingBeaconsSent);
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire { Type = Wire.Typing, Room = RefTo(room, member) });
    }

    internal void SendTypingToPerson(PeerId person)
    {
        if (!_typingIndicators || IsNotesChat(person) || !TypingDue("d:" + person.Value)) return;
        Interlocked.Increment(ref _typingBeaconsSent);
        foreach (var device in DevicesOf(person))
            Send(device.Connection, new Wire { Type = Wire.Typing });
    }

    private void OnTyping(PeerState peer, Wire wire)
    {
        if (!_typingIndicators || IsBlocked(peer.Id)) return;
        if (wire.Room != null)
        {
            // Not from our own other devices: you typing on your phone is not someone in the room typing.
            if (IsSibling(peer) || IsMyDevice(peer.Id)) return;
            if (ResolveRoom(peer, wire.Room) is not { } room || !room.MemberStates.ContainsKey(peer.Id) || IsBannedIn(room, peer.Id) || !TypingAllowed(room)) return;
            bool wasTyping = room.Typing.Any(p => p.Id == peer.Id);
            long until = Environment.TickCount64 + (long)TypingLifetime.TotalMilliseconds;
            room.TypingUntil[peer.Id] = until;
            if (!wasTyping) room.RaiseTypingChanged();
            _ = ExpireTypingAsync(() =>
            {
                // A newer beacon moved the time on; that one has its own timer.
                if (room.TypingUntil.TryGetValue(peer.Id, out var current) && current == until && room.TypingUntil.TryRemove(new(peer.Id, until))) room.RaiseTypingChanged();
            });
        }
        else
        {
            // Typing never starts a conversation: it is shown only in one that is already there, and not from our own other devices.
            if (IsSibling(peer)) return;
            if (!_directChats.TryGetValue(peer.AccountId, out var chat)) return;
            bool wasTyping = chat.IsTyping;
            long until = Environment.TickCount64 + (long)TypingLifetime.TotalMilliseconds;
            Volatile.Write(ref chat.TypingUntil, until);
            if (!wasTyping) chat.RaiseTypingChanged();
            _ = ExpireTypingAsync(() =>
            {
                if (Interlocked.CompareExchange(ref chat.TypingUntil, 0, until) == until) chat.RaiseTypingChanged();
            });
        }
    }

    private async Task ExpireTypingAsync(Action expire)
    {
        try
        {
            await Task.Delay(TypingLifetime + TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
            expire();
        }
        catch (Exception e) { _options.Log?.Invoke($"typing expiry failed: {e.Message}"); }
    }
}
