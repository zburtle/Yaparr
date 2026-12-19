using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class ProfileStatusTests
{
    [Fact]
    public async Task Nothing_is_shared_until_a_person_sets_it()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);
        Assert.True(alice.MyStatus.IsEmpty);
        Assert.True(alice.MyProfile.IsEmpty);
        Assert.False(alice.DoNotDisturb);
        Assert.Null(bob.StatusOf(alice.AccountId));
        Assert.Null(bob.ProfileOf(alice.AccountId));
    }

    [Fact]
    public async Task A_status_and_do_not_disturb_reach_the_room_and_clear_again()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);

        alice.SetStatus(new UserStatus("In a meeting", "📅", Dnd: true));
        Assert.True(alice.DoNotDisturb);
        await TestUtil.WaitFor(() => bob.StatusOf(alice.AccountId) != null);
        var seen = bob.StatusOf(alice.AccountId)!;
        Assert.Equal("In a meeting", seen.Text);
        Assert.Equal("📅", seen.Emoji);
        Assert.True(seen.Dnd);

        alice.SetStatus(null);
        Assert.False(alice.DoNotDisturb);
        await TestUtil.WaitFor(() => bob.StatusOf(alice.AccountId) == null);
    }

    [Fact]
    public async Task A_game_reaches_the_room_and_clears_again()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);
        Assert.Null(bob.PlayingOf(alice.AccountId));

        alice.SetPlaying(new GameActivity("Portal 2", 620));
        await TestUtil.WaitFor(() => bob.PlayingOf(alice.AccountId) != null);
        Assert.Equal(new GameActivity("Portal 2", 620), bob.PlayingOf(alice.AccountId));
        Assert.True(bob.StatusOf(alice.AccountId) == null);   // a game is not a status

        alice.SetPlaying(null);
        await TestUtil.WaitFor(() => bob.PlayingOf(alice.AccountId) == null);
    }

    [Fact]
    public async Task A_status_is_passed_on_to_a_member_only_connected_through_someone_else()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        using var carol = TestUtil.NewNode(hub, "carol");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        var rc = await carol.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 1 && rb.Members.Count >= 1 && rc.Members.Count >= 1);
        alice.SetStatus(new UserStatus("Away", "", false));
        await TestUtil.WaitFor(() => bob.StatusOf(alice.AccountId)?.Text == "Away" && carol.StatusOf(alice.AccountId)?.Text == "Away");
    }

    [Fact]
    public async Task A_status_set_on_one_device_is_the_accounts_on_the_other()
    {
        var hub = new InMemoryDiscoveryHub();
        using var firstId = PeerIdentity.Generate();
        using var secondId = firstId.CreateDevice();
        using var desktop = TestUtil.NewNode(hub, "zach", identity: firstId);
        // Linked with the account's signing key, as the app does before it links a device: with a key of its own the phone's profile was refused by a friend
        // who had met the desktop (it showed "a post-quantum key that is not the one remembered"), and the test sometimes timed out.
        using var phone = TestUtil.NewNode(hub, "zach", identity: secondId, accountEntries: desktop.PostQuantumKeyEntries());
        using var friend = TestUtil.NewNode(hub, "bob");
        var rd = await desktop.JoinRoomAsync("lobby");
        var rp = await phone.JoinRoomAsync("lobby");
        var rf = await friend.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => rd.Members.Count == 2 && rp.Members.Count == 2 && rf.Members.Count == 2);

        phone.SetProfile("Hello there", new[] { "https://example.org/me" });
        phone.SetStatus(new UserStatus("Focus", "", true));
        await TestUtil.WaitFor(() => desktop.DoNotDisturb && desktop.MyStatus.Text == "Focus" && desktop.MyProfile.Bio == "Hello there");
        Assert.Equal(new[] { "https://example.org/me" }, desktop.MyProfile.Links);
        await TestUtil.WaitFor(() => friend.StatusOf(desktop.AccountId)?.Dnd == true && friend.ProfileOf(desktop.AccountId)?.Bio == "Hello there");
    }

    [Fact]
    public async Task A_profile_reaches_the_room_later_arrivals_and_can_be_cleared()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        alice.SetProfile("Bike nerd", new[] { "https://example.org", "http://example.com/a" });
        using var bob = TestUtil.NewNode(hub, "bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => bob.ProfileOf(alice.AccountId) != null);
        var profile = bob.ProfileOf(alice.AccountId)!;
        Assert.Equal("Bike nerd", profile.Bio);
        Assert.Equal(2, profile.Links.Count);

        alice.SetProfile("", null);
        await TestUtil.WaitFor(() => bob.ProfileOf(alice.AccountId) == null);
    }

    [Fact]
    public void Limits_and_link_rules_are_enforced()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        Assert.Throws<ArgumentException>(() => alice.SetProfile(new string('x', ChatNode.MaxBio + 1)));
        Assert.Throws<ArgumentException>(() => alice.SetProfile("hi", new[] { "javascript:alert(1)" }));
        Assert.Throws<ArgumentException>(() => alice.SetProfile("hi", new[] { "https://a.example", "https://b.example", "https://c.example", "https://d.example" }));
        Assert.Throws<ArgumentException>(() => alice.SetStatus(new UserStatus(new string('x', SignedPresence.MaxStatus + 1))));
        Assert.True(alice.MyProfile.IsEmpty);
        Assert.True(ChatNode.IsProfileLink("https://example.org/x"));
        Assert.False(ChatNode.IsProfileLink("ftp://example.org"));
        Assert.False(ChatNode.IsProfileLink("https://exa mple.org"));
    }

    [Fact]
    public void A_status_without_its_signature_is_dropped_but_the_beacon_still_counts()
    {
        using var id = PeerIdentity.Generate();
        var beacon = SignedPresence.Create(id, "room", "alice", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), gone: false, new UserStatus("Busy", "🔥", true));
        Assert.True(SignedPresence.Verify(beacon, "room"));
        Assert.Equal("Busy", SignedPresence.Trusted(beacon, "room").Status);

        // Changed on the way: the old signature still holds, so the person is online, but the status is not believed.
        var forged = beacon with { Status = "Send me money" };
        Assert.True(SignedPresence.Verify(forged, "room"));
        var trusted = SignedPresence.Trusted(forged, "room");
        Assert.Null(trusted.Status);
        Assert.Null(trusted.Dnd);

        // One with no status at all is exactly what older versions send.
        var plain = SignedPresence.Create(id, "room", "alice", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), gone: false);
        Assert.Null(plain.Sig2);
        Assert.Null(plain.Status);
    }
}
