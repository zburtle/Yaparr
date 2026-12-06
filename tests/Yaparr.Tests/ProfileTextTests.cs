using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Desktop;
using Yaparr.Discovery;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class ProfileTextTests
{
    [Fact]
    public void A_status_is_one_line_with_do_not_disturb_last()
    {
        Assert.Equal("🌴 On holiday · Do Not Disturb", ProfileText.StatusLine(new UserStatus("On holiday", "🌴", true)));
        Assert.Equal("On holiday", ProfileText.StatusLine(new UserStatus("On holiday")));
        Assert.Equal("🌴", ProfileText.StatusLine(new UserStatus("", "🌴")));
        Assert.Equal("Do Not Disturb", ProfileText.StatusLine(new UserStatus("", "", true)));
        Assert.Equal("", ProfileText.StatusLine(new UserStatus()));
    }

    [Fact]
    public void The_summary_says_when_nothing_is_shared()
    {
        Assert.Contains("Nothing shared", ProfileText.Summary(new UserStatus(), new UserProfile("", Array.Empty<string>())));
        var text = ProfileText.Summary(new UserStatus("Busy", "", false), new UserProfile("Hi", new[] { "https://a.example" }));
        Assert.Equal("Busy\nHi\nhttps://a.example", text);
    }

    [Fact]
    public void Typed_links_lose_blanks_and_gain_a_scheme()
    {
        Assert.Equal(new[] { "https://example.org", "http://a.example/x" }, ProfileText.ParseLinks(new string?[] { " example.org ", "", null, "http://a.example/x" }));
    }

    [Fact]
    public void A_person_in_the_list_shows_their_status_and_profile_only_when_they_have_them()
    {
        var plain = new PeerVm("a", "Ann", true, DateTimeOffset.Now);
        Assert.False(plain.HasStatusLine);
        Assert.False(plain.HasBio);
        Assert.False(plain.HasLinks);
        var rich = plain with { Status = new UserStatus("Away", "💤", true), Profile = new UserProfile("Bike nerd", new[] { "https://a.example", "https://b.example" }) };
        Assert.Equal("💤 Away · Do Not Disturb", rich.StatusLine);
        Assert.Equal("Bike nerd", rich.Bio);
        Assert.Equal("https://a.example\nhttps://b.example", rich.LinkLines);
    }

    [Fact]
    public async Task Others_hear_when_a_status_changes_but_not_on_every_beacon()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice", presenceInterval: TimeSpan.FromSeconds(1));
        using var bob = TestUtil.NewNode(hub, "bob", presenceInterval: TimeSpan.FromSeconds(1));
        int seen = 0;
        bob.StatusSeen += account => { if (account == alice.AccountId) Interlocked.Increment(ref seen); };
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);
        await Task.Delay(5000);   // several beacons with no status
        Assert.Equal(0, seen);
        alice.SetStatus(new UserStatus("Hi"));
        await TestUtil.WaitFor(() => Volatile.Read(ref seen) >= 1);
        await Task.Delay(5000);   // several more with the same one
        Assert.Equal(1, Volatile.Read(ref seen));
    }
}
