using Yaparr.Identity;

namespace Yaparr.Chat;

// Deleting a direct chat: everything of the conversation up to now goes, on every device of the account, and nothing of it comes back. The time it was deleted is an entry of
// the account (dclr:<person>), so it reaches devices that are away when they next meet one that has it, or the account's cloud copy; each device removes what it holds of the
// conversation up to that time for good (the store's list of removed messages, which also keeps the account's kept history from bringing it back), and refuses an older copy
// that turns up later from anywhere (DirectHistory.DeletedUpTo). It is deleted for you only: the other person keeps their copy. A message they send afterwards starts the
// conversation again.
public sealed partial class ChatNode
{
    private const string DeletedChatPrefix = "dclr:";

    // Chats deleted since they were last announced: the next message in one is announced again (IncomingDirectChat), even if something asked for the chat meanwhile.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PeerId, byte> _deletedChats = new();

    // The chat a message that arrived belongs to; one that is new (or was deleted) is announced.
    private DirectChat ChatForIncoming(PeerId person)
    {
        bool existed = _directChats.ContainsKey(person);
        var chat = GetDirectChat(person);
        if (_deletedChats.TryRemove(person, out _) || !existed) IncomingDirectChat?.Invoke(chat);
        return chat;
    }

    /// <summary>A direct chat was deleted, here or on another of your devices: it has nothing left to show, and is no longer among the chats until a new message arrives.</summary>
    public event Action<DirectChat>? DirectChatDeleted;

    /// <summary>
    /// Deletes the direct chat with this person and its history, on every device of your account: everything up to now is removed for good, messages of yours that were still
    /// waiting to be sent are not sent, and no older copy of it is kept again. The other person keeps theirs. False for the chat with yourself (<see cref="NotesChat"/>),
    /// which cannot be deleted.
    /// </summary>
    public bool DeleteDirectChat(PeerId person)
    {
        if (IsNotesChat(person) || !IsValidPeerId(person.Value)) return false;
        long upTo = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), DirectDeletedUpTo(person.Value));
        Stamp(DeletedChatPrefix + person.Value, upTo.ToString(System.Globalization.CultureInfo.InvariantCulture), deleted: false);
        ApplyDirectDeleted(person, upTo);
        // A deleted chat is not kept pinned (the pin would be for a chat that is gone); the pin is an entry of the account too, so this reaches the other devices.
        if (IsPinId(person.Value)) Unpin(false, person.Value);
        return true;
    }

    // When the conversation with this person was last deleted (0 if never).
    private long DirectDeletedUpTo(string person)
    {
        lock (_acctGate)
            return _acct.TryGetValue(DeletedChatPrefix + person, out var e) && !e.Deleted
                && long.TryParse(e.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms) ? ms : 0;
    }

    // An entry that says a conversation was deleted (made here or on another device).
    private void ApplyDeletedChatEntry(AccountEntry e)
    {
        var id = e.Key[DeletedChatPrefix.Length..];
        if (e.Deleted || !IsValidPeerId(id) || id == AccountId.Value) return;
        if (!long.TryParse(e.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var upTo) || upTo <= 0) return;
        ApplyDirectDeleted(new PeerId(id), upTo);
    }

    private void ApplyDirectDeleted(PeerId person, long upTo)
    {
        // What was waiting to be sent is not sent.
        foreach (var (id, outgoing) in _outbox.ToList())
            if (outgoing.DirectPeer == person && _outbox.TryRemove(id, out _)) ForgetPendingDirect(id);
        ForgetDeliveries(person.Value);
        var gone = _directHistory.DeleteUpTo(person.Value, upTo);
        if (gone.Count > 0)
        {
            ReleasePictureFiles(gone.Select(r => Attachment.TryParse(r.Text, out var a, out _) ? a.Hash : null).OfType<string>().Distinct().ToList());
            ReleaseFileOffers(gone.Select(r => r.Text));
        }
        // Anything newer (a message that arrived after the time it was deleted on another device) stays, and so does the chat.
        if (_directHistory.Any(person.Value))
        {
            if (_directChats.TryGetValue(person, out var kept)) kept.RaiseHistoryChanged();
            return;
        }
        // Forgotten, so the next message from them shows as a new chat again (IncomingDirectChat).
        var chat = _directChats.TryRemove(person, out var held) ? held : new DirectChat(this, person);
        _deletedChats[person] = 0;
        chat.RaiseHistoryChanged();
        DirectChatDeleted?.Invoke(chat);
    }
}
