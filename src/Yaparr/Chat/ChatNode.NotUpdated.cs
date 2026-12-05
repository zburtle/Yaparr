using System.Collections.Concurrent;
using Yaparr.Identity;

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

    /// <summary>They were turned away, because this device only connects with post-quantum key exchange (<see cref="ChatNode.RequirePostQuantum"/>).</summary>
    public bool Refused { get; init; }
}

public sealed partial class ChatNode
{
    /// <summary>The people of a room, among those connected to this device, who have not updated.</summary>
    public NotUpdated GetNotUpdated(ChatRoom room) =>
        RefusedAmong((device, _) => { lock (room.IndirectGate) return room.Presence.ContainsKey(device); }) ?? NotUpdatedAmong(room.MemberStates.Values);

    /// <summary>Whether the other person of a direct chat, or one of your own devices (the messages go there too), has not updated.</summary>
    public NotUpdated GetNotUpdated(DirectChat chat) =>
        RefusedAmong((_, account) => !chat.IsNotes && account == chat.PeerId)
        ?? NotUpdatedAmong((chat.IsNotes ? new List<PeerState>() : DevicesOf(chat.PeerId)).Concat(_peers.Values.Where(IsSibling)));

    private readonly ConcurrentDictionary<PeerId, PeerId> _refused = new();   // a device that was turned away, and its account

    /// <summary>
    /// Only connect to devices that do post-quantum key exchange; older versions are turned away, your own devices included. It covers connections:
    /// what an older version wrote can still arrive through members who have updated, or a mailbox.
    /// </summary>
    public bool RequirePostQuantum
    {
        get => Network.RequirePostQuantum;
        set
        {
            if (!value) _refused.Clear();
            Network.RequirePostQuantum = value;
        }
    }

    /// <summary>Someone was turned away, or someone who had been has since connected.</summary>
    public event Action? RefusedPeersChanged;

    private void OnRefusedClassical(PeerId device, PeerId account)
    {
        if (IsBlocked(device) || !_refused.TryAdd(device, account)) return;
        _options.Log?.Invoke($"turned away {device.Short}: it has not updated to post-quantum key exchange, which is required here");
        RefusedPeersChanged?.Invoke();
    }

    private void ForgetRefused(PeerId device)
    {
        if (_refused.TryRemove(device, out _)) RefusedPeersChanged?.Invoke();
    }

    // The ones turned away that concern a chat, and your own devices among those turned away; null when there are none.
    private NotUpdated? RefusedAmong(Func<PeerId, PeerId, bool> concerns)
    {
        if (_refused.IsEmpty) return null;
        var own = _refused.Any(kv => kv.Value == AccountId);
        var people = _refused.Where(kv => kv.Value != AccountId && concerns(kv.Key, kv.Value)).Select(kv => kv.Value).Distinct()
            .Select(account => _directChats.TryGetValue(account, out var chat) ? chat.DisplayName : DirectNameOf(account) ?? account.Short).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        return own || people.Count > 0 ? new NotUpdated(people, own) { Refused = true } : null;
    }

    private NotUpdated NotUpdatedAmong(IEnumerable<PeerState> devices)
    {
        var behind = devices.Where(p => !p.Connection.IsPostQuantum && !IsBlocked(p.Id)).ToList();
        var people = behind.Where(p => !IsSibling(p)).GroupBy(p => p.AccountId)
            .Select(g => g.First().Info.DisplayName).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new NotUpdated(people, behind.Any(IsSibling));
    }
}
