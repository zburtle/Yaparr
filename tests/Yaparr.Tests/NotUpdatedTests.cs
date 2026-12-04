using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Who the warning over a chat names: people connected with a version without post-quantum key exchange.</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class NotUpdatedTests
{
    private static PeerNetworkOptions Old => new() { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = false };

    [Fact]
    public async Task A_room_and_a_direct_chat_name_who_has_not_updated_while_they_are_connected()
    {
        var hub = new InMemoryDiscoveryHub();
        using var me = TestUtil.NewNode(hub, "me");
        using var current = TestUtil.NewNode(hub, "cat");
        var room = await me.JoinRoomAsync("lobby");
        await current.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => me.ConnectedPeers.Count == 1, 15_000);
        Assert.False(me.GetNotUpdated(room).Any);

        PeerId oldId;
        {
            using var old = TestUtil.NewNode(hub, "ollie", network: Old);
            oldId = old.Id;
            await old.JoinRoomAsync("lobby");
            await TestUtil.WaitFor(() => me.GetNotUpdated(room).Any, 15_000);
            Assert.Equal(new[] { "ollie" }, me.GetNotUpdated(room).People);
            Assert.False(me.GetNotUpdated(room).OwnDevice);

            Assert.Equal(new[] { "ollie" }, me.GetNotUpdated(await me.OpenDirectChatAsync(oldId)).People);
            Assert.False(me.GetNotUpdated(await me.OpenDirectChatAsync(current.Id)).Any);
        }
        await TestUtil.WaitFor(() => !me.GetNotUpdated(room).Any, 20_000);
    }

    [Fact]
    public async Task Your_own_device_that_has_not_updated_counts_in_every_chat()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        using var linked = identity.CreateDevice();
        using var me = TestUtil.NewNode(hub, "me", identity: identity);
        using var old = TestUtil.NewNode(hub, "me", identity: linked, network: Old);
        var room = await me.JoinRoomAsync("lobby");
        await old.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => me.GetNotUpdated(room).OwnDevice, 15_000);
        Assert.Empty(me.GetNotUpdated(room).People);
        Assert.True(me.GetNotUpdated(me.NotesChat).OwnDevice);
    }

    [Fact]
    public void The_warning_names_them()
    {
        Assert.Null(NotUpdatedNotice.Text(new NotUpdated(Array.Empty<string>(), false)));
        Assert.StartsWith("Sam hasn't updated Yaparr, so this chat may not be secure.", NotUpdatedNotice.Text(new NotUpdated(new[] { "Sam" }, false)));
        Assert.StartsWith("Alex and Sam haven't updated", NotUpdatedNotice.Text(new NotUpdated(new[] { "Alex", "Sam" }, false)));
        Assert.StartsWith("Your other device hasn't updated", NotUpdatedNotice.Text(new NotUpdated(Array.Empty<string>(), true)));
        Assert.StartsWith("Your other device, Alex and 1 other haven't", NotUpdatedNotice.Text(new NotUpdated(new[] { "Alex", "Sam" }, true)));
        Assert.StartsWith("Alex, Kim and 2 others haven't", NotUpdatedNotice.Text(new NotUpdated(new[] { "Alex", "Kim", "Lee", "Sam" }, false)));
    }
}
