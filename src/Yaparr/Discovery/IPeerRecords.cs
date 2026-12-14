using System.Net;
using Yaparr.Identity;

namespace Yaparr.Discovery;

/// <summary>A friend who relays for a device (see <c>ChatNode.RelayForFriends</c>), and where a stranger can dial them.</summary>
public sealed record FriendRelayAddress(PeerId Relay, IPEndPoint EndPoint);

/// <summary>A device, and a friend of theirs to reach them through.</summary>
public sealed record ListedRelay(PeerId Device, PeerId Relay, IPEndPoint EndPoint);

/// <summary>
/// Discovery that can store and fetch "where is this peer right now" for one specific peer, so a newer address
/// replaces an older one instead of piling up beside it.
/// </summary>
public interface IPeerRecords
{
    /// <summary>Publishes where we can be reached. Returns how many nodes stored it.</summary>
    Task<int> PublishAsync(IReadOnlyList<IPEndPoint> endpoints, CancellationToken ct = default);

    /// <summary>The newest address list that <paramref name="peer"/> published, or an empty list.</summary>
    Task<IReadOnlyList<IPEndPoint>> LookupAsync(PeerId peer, CancellationToken ct = default);

    /// <summary>The newest addresses of the other devices of the person <paramref name="account"/> (not the device whose id it is: <see cref="LookupAsync"/> finds that one), or an empty list.</summary>
    Task<IReadOnlyList<IPEndPoint>> LookupAccountAsync(PeerId account, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<IPEndPoint>>(Array.Empty<IPEndPoint>());

    /// <summary>Publishes where we can be reached, and the friends we can be reached through. A store that cannot hold those publishes the addresses alone.</summary>
    Task<int> PublishAsync(IReadOnlyList<IPEndPoint> endpoints, IReadOnlyList<FriendRelayAddress> relays, CancellationToken ct = default) => PublishAsync(endpoints, ct);

    /// <summary>The friends that <paramref name="peer"/> (a device, or a person's devices) listed to go through, or an empty list.</summary>
    Task<IReadOnlyList<ListedRelay>> LookupRelaysAsync(PeerId peer, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ListedRelay>>(Array.Empty<ListedRelay>());
}
