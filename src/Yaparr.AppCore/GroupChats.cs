using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>
/// Group chats: a small room made to talk with a few people, which the apps list with the direct chats and show without channels. Which rooms are group chats is kept
/// in <see cref="AppSettings.GroupChats"/> (synced, see <see cref="SettingsSync"/>); a room becomes one when it is made as one, or joined from an invitation that says so
/// (<see cref="RoomInvite.Group"/>). Underneath it is a room like any other.
/// </summary>
public static class GroupChats
{
    /// <summary>The most people a group chat is made with, you included (more fit, as in any room, if someone invites them).</summary>
    public const int MaxPeople = 10;

    public static bool Is(AppSettings s, string? roomId) => roomId != null && s.GroupChats.Contains(roomId);

    /// <summary>Notes that a room is a group chat. True if that is new.</summary>
    public static bool Mark(AppSettings s, string roomId)
    {
        if (roomId.Length == 0 || s.GroupChats.Contains(roomId)) return false;
        s.GroupChats.Add(roomId);
        return true;
    }

    /// <summary>Notes that a room is not a group chat (any more). True if it was.</summary>
    public static bool Unmark(AppSettings s, string roomId) => s.GroupChats.Remove(roomId);

    /// <summary>The name a new group chat starts with: the people in it, you first ("Ana, Ben and Cy"), cut to fit an invitation.</summary>
    public static string NameFor(string me, IReadOnlyList<string> others)
    {
        var all = new List<string> { me };
        all.AddRange(others);
        var name = all.Count <= 1 ? all[0] : string.Join(", ", all.Take(all.Count - 1)) + " and " + all[^1];
        return RoomInvite.CleanName(name);
    }
}
