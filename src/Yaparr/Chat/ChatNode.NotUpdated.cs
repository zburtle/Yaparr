namespace Yaparr.Chat;

/// <summary>
/// Who in a chat is on a version of Yaparr without post-quantum key exchange (docs/post-quantum.md), going by the connections there are right now.
/// People who are not connected to this device are not judged.
/// </summary>
/// <param name="People">The names of the other people with such a device, one for each person.</param>
/// <param name="OwnDevice">One of your own other devices is one.</param>
public sealed record NotUpdated(IReadOnlyList<string> People, bool OwnDevice)
{
    public bool Any => OwnDevice || People.Count > 0;
}

public sealed partial class ChatNode
{
    /// <summary>The people of a room, among those connected to this device, who have not updated.</summary>
    public NotUpdated GetNotUpdated(ChatRoom room) => NotUpdatedAmong(room.MemberStates.Values);

    /// <summary>Whether the other person of a direct chat, or one of your own devices (the messages go there too), has not updated.</summary>
    public NotUpdated GetNotUpdated(DirectChat chat) =>
        NotUpdatedAmong((chat.IsNotes ? new List<PeerState>() : DevicesOf(chat.PeerId)).Concat(_peers.Values.Where(IsSibling)));

    private NotUpdated NotUpdatedAmong(IEnumerable<PeerState> devices)
    {
        var behind = devices.Where(p => !p.Connection.IsPostQuantum && !IsBlocked(p.Id)).ToList();
        var people = behind.Where(p => !IsSibling(p)).GroupBy(p => p.AccountId)
            .Select(g => g.First().Info.DisplayName).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new NotUpdated(people, behind.Any(IsSibling));
    }
}
