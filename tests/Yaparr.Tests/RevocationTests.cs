using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Shutting a lost device out (ChatNode.Revocation).
[Trait(TestTraits.Category, TestTraits.Integration)]
public class RevocationTests
{
    private static int Others(ChatRoom room) => room.Members.Count;

    [Fact]
    public async Task A_removed_device_stops_and_nobody_it_knew_takes_it_again()
    {
        var hub = new InMemoryDiscoveryHub();
        using var first = PeerIdentity.Generate();
        using var second = first.CreateDevice();
        using var laptop = TestUtil.NewNode(hub, "alice", identity: first);
        using var phone = TestUtil.NewNode(hub, "alice", identity: second);
        using var bob = TestUtil.NewNode(hub, "bob");
        laptop.Start();
        phone.Start();
        bob.Start();
        var laptopRoom = await laptop.JoinRoomAsync("revoke");
        var phoneRoom = await phone.JoinRoomAsync("revoke");
        var bobRoom = await bob.JoinRoomAsync("revoke");
        await TestUtil.WaitFor(() => Others(bobRoom) == 2 && Others(laptopRoom) == 2 && Others(phoneRoom) == 2, 30_000);

        var removed = false;
        phone.RemovedFromAccount += () => removed = true;
        laptop.RevokeDevice(phone.Id);

        await TestUtil.WaitFor(() => removed && Others(bobRoom) == 1 && Others(laptopRoom) == 1 && Others(phoneRoom) == 0, 30_000);
        Assert.True(phone.IsRemovedFromAccount);
        Assert.False(laptop.IsRemovedFromAccount);
        Assert.Contains(phone.Id, laptop.MyRevokedDevices);

        // Someone who joins afterwards hears of the removal from Bob and Alice and does not take the phone either.
        using var carol = TestUtil.NewNode(hub, "carol");
        carol.Start();
        var carolRoom = await carol.JoinRoomAsync("revoke");
        await TestUtil.WaitFor(() => Others(carolRoom) == 2, 30_000);
        await Task.Delay(2000);
        Assert.DoesNotContain(carolRoom.Members, m => m.Id == phone.Id);
    }

    [Fact]
    public async Task A_person_can_only_remove_their_own_devices()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        alice.Start();
        bob.Start();
        var aliceRoom = await alice.JoinRoomAsync("revoke-other");
        var bobRoom = await bob.JoinRoomAsync("revoke-other");
        await TestUtil.WaitFor(() => Others(aliceRoom) == 1 && Others(bobRoom) == 1, 30_000);

        // Bob naming Alice's device changes nothing: it is not one of Bob's.
        bob.RevokeDevice(alice.Id);
        await Task.Delay(2000);
        Assert.False(alice.IsRemovedFromAccount);
        Assert.Equal(1, Others(aliceRoom));
        Assert.Throws<ArgumentException>(() => alice.RevokeDevice(alice.Id));
    }

    [Fact]
    public async Task A_removal_is_remembered_across_a_restart()
    {
        var folder = Directory.CreateTempSubdirectory("yaparr-revoke").FullName;
        try
        {
            var hub = new InMemoryDiscoveryHub();
            using var first = PeerIdentity.Generate();
            using var second = first.CreateDevice();
            var cache = Path.Combine(folder, "peers.json");
            using (var laptop = TestUtil.NewNode(hub, "alice", identity: first, peerCachePath: cache))
            {
                laptop.Start();
                laptop.RevokeDevice(second.Id);
            }
            using var again = TestUtil.NewNode(hub, "alice", identity: first, peerCachePath: cache);
            again.Start();
            Assert.Contains(second.Id, again.MyRevokedDevices);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
