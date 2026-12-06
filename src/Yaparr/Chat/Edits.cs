using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>What an edited message says now: the new words, and when the edit was made.</summary>
public sealed record MessageEdit(string Body, long Ts);

internal static class EditTally
{
    /// <summary>
    /// Which messages have been edited, and to what. An edit counts only when the account that signed it is the account that wrote the message it names (so nobody can
    /// change what someone else said); of several edits of one message the latest wins, and at the same moment the key decides, so every device comes to the same answer.
    /// Edits that are about a message not in <paramref name="authorOf"/> (not held) are ignored, which is also how an edit of a deleted message is dropped.
    /// </summary>
    /// <param name="messages">Messages as kept: their key, who sent them (a device), the time and the text; any that are not edits are skipped.</param>
    /// <param name="accountOf">The person a device belongs to.</param>
    /// <param name="authorOf">The device that sent the message with a key, or null when it is not held or not shown.</param>
    public static IReadOnlyDictionary<string, MessageEdit> Build(IEnumerable<(string Key, string From, long Ts, string Text)> messages, Func<string, PeerId> accountOf, Func<string, string?> authorOf)
    {
        var latest = new Dictionary<string, (long Ts, string Key, string Body)>();
        foreach (var (key, from, ts, text) in messages)
        {
            if (!MessageEnvelope.TryReadEdit(text, out var target, out var body)) continue;
            if (authorOf(target) is not { } author || accountOf(author) != accountOf(from)) continue;
            if (latest.TryGetValue(target, out var old) && !(ts > old.Ts || ts == old.Ts && string.CompareOrdinal(key, old.Key) > 0)) continue;
            latest[target] = (ts, key, body);
        }
        return latest.ToDictionary(kv => kv.Key, kv => new MessageEdit(kv.Value.Body, kv.Value.Ts));
    }
}
