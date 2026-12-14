using System.Collections.Concurrent;
using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Discovery.Dht;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Friends relay for each other: someone behind a strict router lists a friend, and a stranger to that friend comes through them.</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class FriendRelayTests
{
    // The address records of the DHT, for nodes that find each other in memory.
    private sealed class Records
    {
        public readonly ConcurrentDictionary<PeerId, (IReadOnlyList<IPEndPoint> EndPoints, IReadOnlyList<FriendRelayAddress> Relays)> Published = new();
    }

    private sealed class Listing(IPeerDiscovery inner, Records records) : IPeerDiscovery, IPeerRecords
    {
        public PeerId Owner;
        public Task AnnounceAsync(byte[] topic, CancellationToken ct = default) => inner.AnnounceAsync(topic, ct);
        public Task<IReadOnlyList<IPEndPoint>> FindPeersAsync(byte[] topic, CancellationToken ct = default) => inner.FindPeersAsync(topic, ct);
        public Task<int> PublishAsync(IReadOnlyList<IPEndPoint> endpoints, CancellationToken ct = default) => PublishAsync(endpoints, Array.Empty<FriendRelayAddress>(), ct);
        public Task<int> PublishAsync(IReadOnlyList<IPEndPoint> endpoints, IReadOnlyList<FriendRelayAddress> relays, CancellationToken ct = default)
        {
            records.Published[Owner] = (endpoints, relays);
            return Task.FromResult(1);
        }
        public Task<IReadOnlyList<IPEndPoint>> LookupAsync(PeerId peer, CancellationToken ct = default) =>
            Task.FromResult(records.Published.TryGetValue(peer, out var r) ? r.EndPoints : Array.Empty<IPEndPoint>());
        public Task<IReadOnlyList<ListedRelay>> LookupRelaysAsync(PeerId peer, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ListedRelay>>(records.Published.TryGetValue(peer, out var r) ? r.Relays.Select(f => new ListedRelay(peer, f.Relay, f.EndPoint)).ToList() : new());
        public void Dispose() => inner.Dispose();
    }

    private static ChatNode NewNode(InMemoryDiscoveryHub hub, Records records, string name, PeerIdentity? identity = null, bool findOwnDevices = true)
    {
        Listing? listing = null;
        var node = TestUtil.NewNode(hub, name, relayCapable: false, identity: identity, findOwnDevices: findOwnDevices, wrapDiscovery: inner => listing = new Listing(inner, records));
        listing!.Owner = node.Id;
        return node;
    }

    // Ana is behind a strict router, Finn is her friend with an open address, and Ben knows neither Finn nor any room. Ana and Ben cannot reach each other.
    private sealed class Three : IDisposable
    {
        public readonly InMemoryDiscoveryHub Hub = new();
        public readonly Records Records = new();
        public readonly ChatNode Ana, Finn, Ben;

        public Three(bool strict = true, bool friends = true, bool finnReachable = true, bool cutOff = true)
        {
            Ana = NewNode(Hub, Records, "ana");
            Finn = NewNode(Hub, Records, "finn");
            Ben = NewNode(Hub, Records, "ben");
            Ana.StrictRouterOverride = strict;
            if (finnReachable) Finn.ReachableEndPointOverride = new IPEndPoint(IPAddress.Loopback, Finn.LocalPort);
            if (cutOff)
            {
                Ana.Mux.OutboundFilter = (_, to) => to.Port != Ben.LocalPort;
                Ben.Mux.OutboundFilter = (_, to) => to.Port != Ana.LocalPort;
            }
            if (friends)
            {
                Ana.SetFriends(new[] { Finn.AccountId });
                Finn.SetFriends(new[] { Ana.AccountId });
            }
            Ana.Start();
            Finn.Start();
            Ben.Start();
        }

        public bool AnaListsFinn => Records.Published.TryGetValue(Ana.Id, out var r) && r.Relays.Any(f => f.Relay == Finn.Id);

        public void Dispose() { Ana.Dispose(); Finn.Dispose(); Ben.Dispose(); }
    }

    [Fact]
    public async Task Someone_behind_a_strict_router_is_reached_through_a_friend_who_shares_nothing_with_the_one_reaching()
    {
        using var t = new Three();
        await TestUtil.WaitFor(() => t.AnaListsFinn, 20_000);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var chat = await t.Ben.OpenDirectChatAsync(t.Ana.Id, cts.Token);
        await TestUtil.WaitFor(() => t.Ana.Network.Get(t.Ben.Id) is { IsRelayed: true }, 20_000);
        Assert.Equal(t.Finn.Id, t.Ben.Network.Get(t.Ana.Id)!.RelayedVia);
        Assert.Equal(t.Finn.Id, t.Ana.Network.Get(t.Ben.Id)!.RelayedVia);

        var got = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        t.Ana.GetDirectChat(t.Ben.Id).MessageReceived += m => got.TrySetResult(m.Text);
        await chat.SendAsync("through a friend");
        Assert.Equal("through a friend", await got.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(t.Finn.RelayStats.ForwardedFrames > 0);
    }

    [Fact]
    public async Task A_listed_friend_is_used_instead_of_the_shared_server()
    {
        using var t = new Three(cutOff: false);
        // The path between Ana and Ben counts as one through the shared server.
        t.Ana.OnSharedServerOverride = c => !c.IsRelayed && c.RemoteId == t.Ben.Id;
        t.Ben.OnSharedServerOverride = c => !c.IsRelayed && c.RemoteId == t.Ana.Id;
        await TestUtil.WaitFor(() => t.AnaListsFinn, 20_000);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await t.Ben.OpenDirectChatAsync(t.Ana.Id, cts.Token);
        await TestUtil.WaitFor(() => t.Ben.Network.Get(t.Ana.Id) is { IsRelayed: true } && t.Ana.Network.Get(t.Ben.Id) is { IsRelayed: true }, 30_000);
        Assert.Equal(t.Finn.Id, t.Ben.Network.Get(t.Ana.Id)!.RelayedVia);
    }

    [Fact]
    public async Task A_friend_in_no_room_of_ours_does_not_take_the_place_of_a_member()
    {
        var hub = new InMemoryDiscoveryHub();
        using var ana = TestUtil.NewNode(hub, "ana");
        using var finn = TestUtil.NewNode(hub, "finn");
        ana.SetFriends(new[] { finn.AccountId });
        finn.SetFriends(new[] { ana.AccountId });
        ana.Start();
        finn.Start();
        await TestUtil.WaitFor(() => ana.Network.Get(finn.Id) != null, 20_000);
        Assert.Equal(0, ana.PeopleConnected);
    }

    [Fact]
    public async Task Friends_who_share_no_room_stay_connected_and_someone_who_can_be_reached_directly_lists_nobody()
    {
        using var t = new Three(strict: false);
        await TestUtil.WaitFor(() => t.Ana.Network.Get(t.Finn.Id) != null, 20_000);
        await Task.Delay(2000);
        Assert.False(t.AnaListsFinn);
        Assert.Null(t.Ana.Network.Get(t.Ben.Id));
    }

    [Fact]
    public async Task A_friend_that_strangers_cannot_dial_is_not_listed()
    {
        using var t = new Three(finnReachable: false);
        await TestUtil.WaitFor(() => t.Ana.Network.Get(t.Finn.Id) != null, 20_000);
        await Task.Delay(2000);
        Assert.False(t.AnaListsFinn);
    }

    [Fact]
    public async Task A_friend_who_turns_it_off_is_no_longer_listed_and_forwards_nothing()
    {
        using var t = new Three();
        await TestUtil.WaitFor(() => t.AnaListsFinn, 20_000);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await t.Ben.OpenDirectChatAsync(t.Ana.Id, cts.Token);
        await TestUtil.WaitFor(() => t.Ana.Network.Get(t.Ben.Id) is { IsRelayed: true }, 20_000);

        t.Finn.RelayForFriends = false;
        await TestUtil.WaitFor(() => !t.AnaListsFinn, 20_000);
        await Task.Delay(500);
        long forwarded = t.Finn.RelayStats.ForwardedFrames;
        await Task.Delay(3000);
        Assert.Equal(forwarded, t.Finn.RelayStats.ForwardedFrames);
    }

    [Fact]
    public async Task Nothing_is_forwarded_between_two_who_are_not_friends_of_the_one_in_the_middle()
    {
        using var t = new Three(friends: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var endPoint = new IPEndPoint(IPAddress.Loopback, t.Finn.LocalPort);
        var ana = t.Ana.Network.Connect(endPoint, t.Finn.Id);
        var ben = t.Ben.Network.Connect(endPoint, t.Finn.Id);
        await Task.WhenAll(ana.WhenEstablished, ben.WhenEstablished).WaitAsync(cts.Token);

        var forced = t.Ben.Network.ConnectVia(t.Ben.Network.Get(t.Finn.Id)!, t.Ana.Id);
        await Task.Delay(2000);
        Assert.Equal(ConnectionState.Connecting, forced.State);
        Assert.Equal(0, t.Finn.RelayStats.ForwardedFrames);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Your_own_device_with_an_open_address_relays_for_the_one_behind_a_strict_router(bool switchedOn)
    {
        var hub = new InMemoryDiscoveryHub();
        var records = new Records();
        var account = PeerIdentity.Generate();
        using var phone = NewNode(hub, records, "phone", account);
        using var home = NewNode(hub, records, "home", account.CreateDevice());
        using var ben = NewNode(hub, records, "ben");
        phone.StrictRouterOverride = true;
        home.ReachableEndPointOverride = new IPEndPoint(IPAddress.Loopback, home.LocalPort);
        home.RelayForFriends = switchedOn;
        phone.Mux.OutboundFilter = (_, to) => to.Port != ben.LocalPort;
        ben.Mux.OutboundFilter = (_, to) => to.Port != phone.LocalPort;
        phone.Start();
        home.Start();
        ben.Start();
        await TestUtil.WaitFor(() => phone.Network.Get(home.Id) != null, 20_000);

        if (!switchedOn)
        {
            await Task.Delay(2000);
            Assert.DoesNotContain(records.Published.TryGetValue(phone.Id, out var none) ? none.Relays : Array.Empty<FriendRelayAddress>(), f => f.Relay == home.Id);
            return;
        }
        await TestUtil.WaitFor(() => records.Published.TryGetValue(phone.Id, out var r) && r.Relays.Any(f => f.Relay == home.Id), 20_000);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Assert.True(await ben.TryListedRelayAsync(phone.Id, cts.Token));
        Assert.Equal(home.Id, ben.Network.Get(phone.Id)!.RelayedVia);
        await TestUtil.WaitFor(() => phone.Network.Get(ben.Id) is { IsRelayed: true }, 20_000);
        Assert.True(home.RelayStats.ForwardedFrames > 0);
    }

    [Fact]
    public async Task A_device_behind_a_strict_router_keeps_looking_for_one_of_its_own_that_can_relay()
    {
        var hub = new InMemoryDiscoveryHub();
        var records = new Records();
        var account = PeerIdentity.Generate();
        using var phone = NewNode(hub, records, "phone", account);
        using var laptop = NewNode(hub, records, "laptop", account.CreateDevice());
        phone.StrictRouterOverride = true;
        phone.Start();
        laptop.Start();
        await TestUtil.WaitFor(() => phone.Network.Get(laptop.Id) != null, 20_000);

        // It comes on later, when the phone is already connected to one of its devices, and it does not go looking: the phone has to find it.
        using var home = NewNode(hub, records, "home", account.CreateDevice(), findOwnDevices: false);
        home.ReachableEndPointOverride = new IPEndPoint(IPAddress.Loopback, home.LocalPort);
        home.Start();
        await TestUtil.WaitFor(() => records.Published.TryGetValue(phone.Id, out var r) && r.Relays.Any(f => f.Relay == home.Id), 30_000);
    }

    [Fact]
    public void A_record_carries_the_friends_to_go_through_and_a_changed_list_is_not_believed()
    {
        var identity = PeerIdentity.Generate();
        var friend = PeerIdentity.Generate().Id;
        var at = new IPEndPoint(IPAddress.Parse("203.0.113.7"), 41000);
        var own = new IPEndPoint(IPAddress.Parse("198.51.100.4"), 40000);
        var value = PeerRecord.Encode(identity, new[] { own }, 1234, new[] { new FriendRelayAddress(friend, at) });

        var record = PeerRecord.Decode(identity.Id, value)!;
        Assert.Equal(own, Assert.Single(record.EndPoints));
        Assert.Equal(new FriendRelayAddress(friend, at), Assert.Single(record.FriendRelays));

        // Someone else's address put in the list: the signature no longer fits, and only the list is ignored.
        var changed = value.ToArray();
        var address = at.Address.GetAddressBytes();
        int where = changed.AsSpan().IndexOf(address);
        changed[where + 3]++;
        var read = PeerRecord.Decode(identity.Id, changed)!;
        Assert.Empty(read.FriendRelays);
        Assert.Single(read.EndPoints);

        Assert.Empty(PeerRecord.Decode(identity.Id, PeerRecord.Encode(identity, new[] { own }, 1234))!.FriendRelays);
    }
}
