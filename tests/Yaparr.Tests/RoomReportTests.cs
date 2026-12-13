using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class RoomReportTests
{
    private sealed record Room(ChatNode Owner, ChatNode B, ChatNode C, ChatRoom Ro, ChatRoom Rb, ChatRoom Rc);

    private static async Task<Room> Trio()
    {
        var hub = new InMemoryDiscoveryHub();
        var a = TestUtil.NewNode(hub, "owner");
        var b = TestUtil.NewNode(hub, "bob");
        var c = TestUtil.NewNode(hub, "carol");
        var key = RoomKey.Generate(a.AccountId);
        var ra = await a.JoinRoomAsync(key, "lobby");
        var rb = await b.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var rc = await c.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 2 && rb.Members.Count >= 2 && rc.Members.Count >= 2, 30_000);
        return new Room(a, b, c, ra, rb, rc);
    }

    private static async Task<ChatMessage> Said(Room t, string text)
    {
        await t.Rc.SendAsync(text);
        await TestUtil.WaitFor(() => t.Rb.GetHistory().Any(m => m.Text == text) && t.Ro.GetHistory().Any(m => m.Text == text), 20_000);
        return t.Rb.GetHistory().Single(m => m.Text == text);
    }

    [Fact]
    public async Task A_report_reaches_the_owner_and_admins_as_a_direct_message_and_not_the_person_reported()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var message = await Said(t, "something rude");

        var atOwner = new List<string>();
        t.Owner.IncomingDirectChat += chat => chat.MessageReceived += m => { lock (atOwner) atOwner.Add(m.Text); };
        var atCarol = 0;
        t.C.IncomingDirectChat += _ => Interlocked.Increment(ref atCarol);

        Assert.True(RoomReport.CanReport(t.B, t.Rb, message));
        var result = await RoomReport.SendAsync(t.B, t.Rb, message, "  not on  ");

        Assert.Equal(t.Owner.AccountId, Assert.Single(result.Sent).To);
        Assert.Equal(0, result.Unreached);
        await TestUtil.WaitFor(() => t.Owner.GetDirectChat(t.B.AccountId).History.Any(m => m.Text == result.Text), 20_000);
        Assert.Contains("lobby", result.Text);
        Assert.Contains("About: carol", result.Text);
        Assert.Contains("Reason: not on\n", result.Text);
        Assert.EndsWith("something rude", result.Text);
        Assert.Equal(0, atCarol);
    }

    [Fact]
    public async Task There_is_nothing_to_report_to_about_your_own_message_or_the_only_person_who_runs_the_room()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        await t.Ro.SendAsync("from the owner");
        await TestUtil.WaitFor(() => t.Rb.GetHistory().Any(m => m.Text == "from the owner"), 20_000);

        // The owner is the only one who runs the room, so there is nobody else to tell about them.
        Assert.False(RoomReport.CanReport(t.B, t.Rb, t.Rb.GetHistory().Single(m => m.Text == "from the owner")));

        var mine = await Said(t, "from carol");
        Assert.False(RoomReport.CanReport(t.C, t.Rc, t.Rc.GetHistory().Single(m => m.Text == "from carol")));

        t.Ro.SetAdmin(t.C.AccountId, true);
        await TestUtil.WaitFor(() => t.Rb.RoleOf(t.C.AccountId) == RoomRole.Admin, 20_000);
        // Carol runs the room now: a report about the owner goes to her, and one about her goes to the owner only.
        Assert.Equal(t.C.AccountId, Assert.Single(RoomReport.Recipients(t.B, t.Rb, t.Owner.AccountId)));
        Assert.Equal(t.Owner.AccountId, Assert.Single(RoomReport.Recipients(t.B, t.Rb, mine.From.Account)));
    }

    [Fact]
    public async Task A_long_message_is_quoted_in_part()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var message = await Said(t, new string('x', RoomReport.MaxQuote + 50));

        var text = RoomReport.Text(t.Rb, message, "");
        Assert.DoesNotContain("Reason:", text);
        Assert.EndsWith(new string('x', RoomReport.MaxQuote) + "…", text);
        Assert.DoesNotContain(new string('x', RoomReport.MaxQuote + 1), text);
    }
}
