using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>The words of the warning over a chat in which someone's post-quantum key has changed, and of the question before it is trusted.</summary>
public static class ChangedKeyNotice
{
    public const string Button = "Trust new key";

    /// <summary>The warning, or null when there is nothing to warn of. With more than one, they are dealt with one at a time, the first named here.</summary>
    public static string? Text(IReadOnlyList<ChangedKey> changed) => changed.Count == 0 ? null
        : $"{changed[0].Name}'s security key has changed. Until you trust the new one, their changes to rooms (admins, bans, channels, room keys) may be ignored.";

    public static string Question(ChangedKey who) =>
        $"{who.Name} is showing a different security key from the one you knew. This happens if they restored an old backup or reinstalled, "
        + "but it can also mean someone is posing as them.\n\nCheck with them another way first, such as in person or by phone. Trust the new key?";
}
