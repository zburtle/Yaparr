using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>What the apps say when the owner replaces a room's key (see <see cref="ChatRoom.RotateSecret"/>).</summary>
public static class RoomKeyReplacement
{
    public const string Title = "Replace the room key";

    private const string Locked = "Banned people and anyone without the key can no longer find the room or talk in it, even if they kept the old invite.";

    /// <summary>Above the list of who to give the new key to.</summary>
    public const string Explanation = "Give the room a new key. Those ticked are given it; anyone who is away gets it when they come back online within about a month.\n\n" + Locked;

    /// <summary>The question when there is nobody to list.</summary>
    public const string NobodyElse = "Nobody else has been seen in this room, so nobody else is given the new key. " + Locked + "\n\nReplace the key?";

    /// <summary>One person in the list: the name, the short id that tells two of a name apart, and why they may not be around.</summary>
    public static string Row(RotationCandidate person) =>
        person.Name + " (" + person.Account.Short + ")" + (person.Online ? "" : person.LeftOut ? ", left out last time" : $", last here {person.LastSeen.LocalDateTime:d}");
}
