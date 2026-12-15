namespace Yaparr.Chat;

public sealed partial class ChatNode
{
    // Members pass on what they hear to everyone they are not known to share it with, so in a large room the same presence note or voice state reached
    // each member from several others. The passing on waits a moment, to hear who else has it, and then goes only to those who have not.
    private const int RelayWaitMs = 250;

    private static void NoteHolder(ChatRoom room, string kind, string from, long ts, string peer) => TakeHolder(room, kind, from, ts, peer);

    // True when this was news: the person is now marked as having it, and had not been.
    private static bool TakeHolder(ChatRoom room, string kind, string from, long ts, string peer)
    {
        lock (room.Holders)
        {
            var key = (kind, from);
            if (!room.Holders.TryGetValue(key, out var h) || h.Ts < ts)
            {
                if (room.Holders.Count >= 2000) room.Holders.Clear();
                h = (ts, new HashSet<string>());
                room.Holders[key] = h;
            }
            return h.Ts == ts && h.Who.Add(peer);
        }
    }

    private void RelayOnce(PeerState from, ChatRoom room, string kind, string author, long ts, Func<string, Wire> build, Func<PeerState, bool>? only = null)
    {
        TakeHolder(room, kind, author, ts, from.Id.Value);
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(RelayWaitMs, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try { Relay(from, room, author, build, member => only?.Invoke(member) != false && TakeHolder(room, kind, author, ts, member.Id.Value)); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
        });
    }
}
