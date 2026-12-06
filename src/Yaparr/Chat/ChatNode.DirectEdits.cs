using Yaparr.Identity;

namespace Yaparr.Chat;

// Editing in a direct chat. It is the same signed "edit" message as in a room (see EditTally), with one difference: a message of a direct chat has no single key.
// It is named by the device that wrote it for you, by your account, or by theirs, depending on who is looking and from which device (MessageKeysOf), so an edit names its
// message by the key of the device that wrote it (which the other side can work out from the message's public key), and every reader matches it against all the keys a message can have.
public sealed partial class ChatNode
{
    // The key this device shows the message by (see ChatMessage.Key).
    private string DirectKeyOnThisDevice(DirectRecord r, PeerId person) => ChatMessage.KeyOf(r.Mine ? Id : person, r.Id);

    // The key the device that wrote a message of yours knows it by: what an edit of it has to name, whichever device you edit from.
    private string DirectWriterKey(DirectRecord r)
    {
        if (r.Pub.Length > 0)
        {
            try { return ChatMessage.KeyOf(PeerId.FromPublicKey(Convert.FromBase64String(r.Pub)), r.Id); }
            catch (FormatException) { }
        }
        return ChatMessage.KeyOf(Id, r.Id);
    }

    private PeerId DirectAuthor(DirectRecord r, PeerId person) => r.Mine ? AccountId : person;

    /// <summary>The messages (each with the record it comes from) with the words their author has changed them to; see <see cref="WithEdits"/>.</summary>
    private IReadOnlyList<ChatMessage> WithDirectEdits(PeerId person, IReadOnlyList<(DirectRecord Record, ChatMessage Message)> shown)
    {
        if (shown.Count == 0) return Array.Empty<ChatMessage>();
        var keysOf = shown.Select(s => (s.Record, s.Message, Keys: MessageKeysOf(s.Record, person).ToList())).ToList();
        var authors = new Dictionary<string, string>();
        foreach (var s in keysOf) foreach (var k in s.Keys) authors[k] = DirectAuthor(s.Record, person).Value;
        var found = _directHistory.ReactionsTo(person.Value, authors.Keys.ToHashSet())
            .Where(e => MessageEnvelope.IsEditText(e.Text)).ToList();
        if (found.Count == 0) return shown.Select(s => s.Message).ToList();
        var edits = EditTally.Build(found.Select(e => (DirectHistory.Key(e), DirectAuthor(e, person).Value, e.Ts, e.Text)), from => new PeerId(from), key => authors.GetValueOrDefault(key));
        if (edits.Count == 0) return shown.Select(s => s.Message).ToList();
        return keysOf.Select(s =>
        {
            var best = s.Keys.Where(edits.ContainsKey).Select(k => edits[k]).OrderByDescending(e => e.Ts).FirstOrDefault();
            return best != null && CanBeEdited(s.Message) ? Edited(s.Message, best) : s.Message;
        }).ToList();
    }

    // An edit that arrived is announced as a change of the message it is about, under the key this device shows that message by (not the editor's).
    internal void AnnounceDirectEdit(PeerId person, string editorKey)
    {
        if (FindDirectByKeys(person.Value, new HashSet<string> { editorKey }).FirstOrDefault() is { } original) GetDirectChat(person).RaiseEdited(DirectKeyOnThisDevice(original, person));
    }

    internal ChatMessage? GetDirectMessage(PeerId person, string key)
    {
        if (!MessageEnvelope.IsKey(key) || FindDirectByKeys(person.Value, new HashSet<string> { key.ToLowerInvariant() }).FirstOrDefault() is not { } r || !IsShownDirect(r, person)) return null;
        return WithDirectEdits(person, new[] { (r, ToDirectMessage(r, person)) })[0];
    }

    /// <summary>Replaces the words of one of your own messages in a direct chat (see <see cref="EditMessage"/>); the other person's devices and your own show the new words.</summary>
    internal string EditDirectMessage(PeerId person, string key, string newText)
    {
        if (IsNotesChat(person)) throw new InvalidOperationException("A note cannot be changed; delete it and write it again.");
        if (!MessageEnvelope.IsKey(key)) throw new ArgumentException("That is not the key of a message.", nameof(key));
        if (string.IsNullOrWhiteSpace(newText)) throw new ArgumentException("A message needs some words.", nameof(newText));
        if (FindDirectByKeys(person.Value, new HashSet<string> { key.ToLowerInvariant() }).FirstOrDefault() is not { } r) throw new KeyNotFoundException("That message is not held here, so it cannot be changed.");
        if (!r.Mine) throw new InvalidOperationException("You can only change your own messages.");
        if (!CanBeEdited(ToDirectMessage(r, person))) throw new InvalidOperationException("Only the words of a plain message can be changed.");
        var id = SendDirectMessage(person, MessageEnvelope.WrapEdit(DirectWriterKey(r), newText.Trim()));
        GetDirectChat(person).RaiseEdited(DirectKeyOnThisDevice(r, person));
        return id;
    }
}
