using Yaparr.Identity;

namespace Yaparr.Chat;

// Who has been in a room is what a replaced secret is handed out by, and each device only sees people while it is running. So the owner's devices
// tell each other who they have seen: when they connect, when one of them opens the room, and when someone new turns up. Nobody else is told.
public sealed partial class ChatNode
{
    private const int RosterBatch = 100;

    private bool OwnsRoom(ChatRoom room) => room.Owner is { } owner && owner == AccountId;

    private void SendRosters(PeerState sibling)
    {
        foreach (var room in _rooms.Values.Where(OwnsRoom))
        {
            RosterRow[] rows;
            lock (room.RosterGate) rows = RosterRows(room);
            SendRoster(sibling, room, rows, ask: false);
        }
    }

    // The room has just been opened here: your devices that are already on send what they know, and get what this one has.
    private void AskSiblingsForRoster(ChatRoom room)
    {
        if (!OwnsRoom(room)) return;
        RosterRow[] rows;
        lock (room.RosterGate) rows = RosterRows(room);
        foreach (var sibling in _peers.Values.Where(IsSibling)) SendRoster(sibling, room, rows, ask: true);
    }

    private void SendRosterToSiblings(ChatRoom room, RosterRow[]? rows = null)
    {
        if (!OwnsRoom(room)) return;
        if (rows == null)
            lock (room.RosterGate) rows = RosterRows(room);
        foreach (var sibling in _peers.Values.Where(IsSibling)) SendRoster(sibling, room, rows, ask: false);
    }

    private void SendRoster(PeerState sibling, ChatRoom room, RosterRow[] rows, bool ask)
    {
        for (int i = 0; i == 0 && ask || i < rows.Length; i += RosterBatch)
            Send(sibling.Connection, new Wire { Type = Wire.Roster, Id = room.Key, Ros = rows.Skip(i).Take(RosterBatch).ToArray(), On = ask && i == 0 ? true : null });
    }

    private void OnRoster(PeerState peer, string roomId, RosterRow[] rows, bool ask)
    {
        if (!IsSibling(peer) || !_rooms.TryGetValue(roomId, out var room) || !OwnsRoom(room)) return;
        if (ask)
        {
            RosterRow[] mine;
            lock (room.RosterGate) mine = RosterRows(room);
            SendRoster(peer, room, mine, ask: false);
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cutoff = now - (long)RosterLifetime.TotalMilliseconds;
        lock (room.RosterGate)
        {
            foreach (var row in rows.Take(RosterBatch))
            {
                if (row == null || !IsValidPeerId(row.A ?? "") || row.N is not { Length: <= 64 } || IsMyDevice(new PeerId(row.A!))) continue;
                long seen = Math.Min(row.T, now), left = Math.Clamp(row.L, 0, now), given = Math.Clamp(row.G, 0, now);
                if (seen < cutoff) continue;
                var merged = room.Roster.TryGetValue(row.A!, out var have)
                    ? new RosterEntry(seen > have.LastSeen ? row.N : have.Name, Math.Max(seen, have.LastSeen), Math.Max(left, have.LeftAt), Math.Max(given, have.GivenAt))
                    : new RosterEntry(row.N, seen, left, given);
                if (merged == have) continue;
                room.Roster[row.A!] = merged;
                room.RosterDirty = true;
            }
            TrimRoster(room);
        }
    }
}
