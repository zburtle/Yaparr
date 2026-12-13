using System.Collections.Concurrent;
using System.Security.Cryptography;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

/// <summary>What became of your own messages, told after the time they are tracked and after a restart (ChatNode.Delivery.cs).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class KeptDeliveryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yaparr-delivery-").FullName;
    private readonly HistoryCipher _cipher = new(RandomNumberGenerator.GetBytes(32));
    private string File_ => Path.Combine(_dir, "delivery.dat");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ChatNode Alice(InMemoryDiscoveryHub hub, PeerIdentity identity, TimeSpan? resendWindow = null) =>
        TestUtil.NewNode(hub, "alice", identity: identity, historyCipher: _cipher, deliveryPath: File_, resendWindow: resendWindow);

    private static async Task<string> SendDelivered(ChatRoom room, string text)
    {
        var seen = new ConcurrentQueue<DeliveryStatus>();
        room.DeliveryChanged += seen.Enqueue;
        string id = await room.SendAsync(text);
        await TestUtil.WaitFor(() => seen.Any(s => s.MessageId == id && s.State == DeliveryState.Delivered), 20_000);
        return id;
    }

    [Fact]
    public async Task Who_got_a_message_is_still_told_after_a_restart()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        var key = RoomKey.Generate(identity.AccountId);
        using var bob = TestUtil.NewNode(hub, "bob");
        await bob.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");

        string id;
        using (var first = Alice(hub, identity))
        {
            var room = await first.JoinRoomAsync(key, "lobby");
            await TestUtil.WaitFor(() => room.Members.Count == 1, 20_000);
            id = await SendDelivered(room, "for bob");
            Assert.False(first.GetDelivery(id)!.Final);
        }
        // Sealed like the history: no names to be read from it.
        Assert.DoesNotContain("bob", File.ReadAllText(File_));

        using var again = Alice(hub, identity);
        Assert.Equal(new DeliveryStatus(id, DeliveryState.Delivered, 1, 1, Final: true), again.GetDelivery(id));
        var to = Assert.Single(again.GetDeliveryDetails(id));
        Assert.Equal(("bob", true), (to.Name, to.Delivered));
        Assert.Null(again.GetDelivery("a message never sent"));
    }

    [Fact]
    public async Task When_tracking_ends_the_last_word_is_told_and_the_details_stay()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        using var alice = Alice(hub, identity, resendWindow: TimeSpan.FromSeconds(3));
        using var bob = TestUtil.NewNode(hub, "bob");
        var room = await alice.JoinRoomAsync("lobby");
        await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => room.Members.Count == 1, 20_000);

        var seen = new ConcurrentQueue<DeliveryStatus>();
        room.DeliveryChanged += seen.Enqueue;
        string id = await room.SendAsync("for bob");

        await TestUtil.WaitFor(() => seen.Any(s => s.MessageId == id && s.Final), 20_000);
        Assert.Equal(DeliveryState.Delivered, seen.Last(s => s.MessageId == id).State);
        await TestUtil.WaitFor(() => alice.GetDelivery(id) is { Final: true }, 20_000);
        Assert.Equal("bob", Assert.Single(room.GetDeliveryDetails(id)).Name);
    }

    [Fact]
    public async Task Leaving_the_room_takes_its_details_along()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        using var bob = TestUtil.NewNode(hub, "bob");
        await bob.JoinRoomAsync("lobby");
        string id;
        using (var alice = Alice(hub, identity))
        {
            var room = await alice.JoinRoomAsync("lobby");
            await TestUtil.WaitFor(() => room.Members.Count == 1, 20_000);
            id = await SendDelivered(room, "for bob");
            await room.LeaveAsync();
            Assert.Null(alice.GetDelivery(id));
        }
        using var again = Alice(hub, identity);
        Assert.Null(again.GetDelivery(id));
    }

    [Fact]
    public async Task Nothing_is_written_about_a_message_on_a_timer()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        using var bob = TestUtil.NewNode(hub, "bob");
        await bob.JoinRoomAsync("lobby");
        string id;
        using (var alice = Alice(hub, identity))
        {
            var room = await alice.JoinRoomAsync("lobby");
            await TestUtil.WaitFor(() => room.Members.Count == 1, 20_000);
            id = await SendDelivered(room, MessageEnvelope.Wrap("soon gone", null, null, disappearAfter: TimeSpan.FromHours(1)));
        }
        using var again = Alice(hub, identity);
        Assert.Null(again.GetDelivery(id));
    }
}
