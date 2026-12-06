using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class ProfileCardTests
{
    [Fact]
    public async Task A_card_shows_what_the_person_shared_and_says_so_when_it_is_nothing()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);

        var empty = ProfileCard.For(bob, alice.AccountId, "alice");
        Assert.True(empty.IsEmpty);
        Assert.Equal("alice", empty.Name);
        Assert.False(empty.IsMe);
        Assert.Equal("They have not shared a profile.", empty.EmptyText);

        alice.SetProfile("Bike nerd", new[] { "https://example.org" });
        alice.SetStatus(new UserStatus("Away", "💤", true));
        await TestUtil.WaitFor(() => !ProfileCard.For(bob, alice.AccountId, "alice").IsEmpty && ProfileCard.For(bob, alice.AccountId, "alice").HasStatus
                                     && ProfileCard.For(bob, alice.AccountId, "alice").HasBio);
        var card = ProfileCard.For(bob, alice.AccountId, "alice");
        Assert.Equal("💤 Away · Do Not Disturb", card.Status);
        Assert.Equal("Bike nerd", card.Bio);
        Assert.Equal(new[] { "https://example.org" }, card.Links);
        Assert.Equal(alice.AccountId.Value, card.Account);
    }

    [Fact]
    public void Your_own_card_knows_it_is_yours()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        var empty = ProfileCard.For(alice, alice.AccountId, "alice");
        Assert.True(empty.IsMe);
        Assert.True(empty.IsEmpty);
        Assert.Contains("settings", empty.EmptyText);
        alice.SetProfile("Hi", null);
        var card = ProfileCard.For(alice, alice.AccountId, "alice");
        Assert.False(card.IsEmpty);
        Assert.Equal("Hi", card.Bio);
    }
}
