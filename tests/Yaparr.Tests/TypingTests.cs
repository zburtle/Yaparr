using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class TypingTests
{
    private static async Task<(ChatNode A, ChatNode B, ChatRoom Ra, ChatRoom Rb)> Two(InMemoryDiscoveryHub hub)
    {
        var a = TestUtil.NewNode(hub, "alice");
        var b = TestUtil.NewNode(hub, "bob");
        var ra = await a.JoinRoomAsync("lobby");
        var rb = await b.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);
        return (a, b, ra, rb);
    }

    [Fact]
    public async Task Typing_in_a_room_shows_to_the_others_and_goes_after_about_five_seconds()
    {
        var hub = new InMemoryDiscoveryHub();
        var (a, b, ra, rb) = await Two(hub);
        using var _ = a; using var __ = b;

        int changes = 0;
        rb.TypingChanged += () => Interlocked.Increment(ref changes);
        ra.SendTyping();
        await TestUtil.WaitFor(() => rb.Typing.Any(p => p.Id == a.Id));
        Assert.Empty(ra.Typing);
        await TestUtil.WaitFor(() => rb.Typing.Count == 0, 10_000);
        await TestUtil.WaitFor(() => Volatile.Read(ref changes) == 2);
    }

    [Fact]
    public async Task Typing_is_sent_at_most_once_every_few_seconds()
    {
        var hub = new InMemoryDiscoveryHub();
        var (a, b, ra, rb) = await Two(hub);
        using var _ = a; using var __ = b;

        int changes = 0;
        rb.TypingChanged += () => Interlocked.Increment(ref changes);
        for (int i = 0; i < 20; i++) ra.SendTyping();
        await TestUtil.WaitFor(() => rb.Typing.Count == 1);
        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref changes));
        // Only one beacon went out, so the time was not moved on by the others.
        Assert.Equal(1, a.TypingBeaconsSentForTests);
    }

    [Fact]
    public async Task With_the_setting_off_you_neither_send_nor_show_typing()
    {
        var hub = new InMemoryDiscoveryHub();
        var (a, b, ra, rb) = await Two(hub);
        using var _ = a; using var __ = b;

        // Bob has it off: he sees nothing from Alice, and Alice's own is on.
        b.TypingIndicators = false;
        ra.SendTyping();
        await Task.Delay(500);
        Assert.Empty(rb.Typing);

        // Alice has it off: she sends nothing, so Bob (turned on again) sees nothing either.
        b.TypingIndicators = true;
        a.TypingIndicators = false;
        int sentBefore = a.TypingBeaconsSentForTests;
        ra.SendTyping();
        await Task.Delay(500);
        Assert.Empty(rb.Typing);
        Assert.Equal(sentBefore, a.TypingBeaconsSentForTests);
    }

    [Fact]
    public async Task Turning_it_off_clears_what_is_showing()
    {
        var hub = new InMemoryDiscoveryHub();
        var (a, b, ra, rb) = await Two(hub);
        using var _ = a; using var __ = b;

        ra.SendTyping();
        await TestUtil.WaitFor(() => rb.Typing.Count == 1);
        var cleared = new TaskCompletionSource();
        rb.TypingChanged += () => cleared.TrySetResult();
        b.TypingIndicators = false;
        await cleared.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(rb.Typing);
    }

    [Fact]
    public async Task A_room_over_the_size_threshold_has_no_typing()
    {
        var hub = new InMemoryDiscoveryHub();
        var nodes = new List<ChatNode>();
        try
        {
            var rooms = new List<ChatRoom>();
            for (int i = 0; i < ChatNode.TypingMaxMembers + 1; i++)
            {
                var n = TestUtil.NewNode(hub, "n" + i);
                nodes.Add(n);
                rooms.Add(await n.JoinRoomAsync("big"));
            }
            await TestUtil.WaitFor(() => rooms.All(r => r.Members.Count == rooms.Count - 1), 60_000);
            rooms[0].SendTyping();
            await Task.Delay(500);
            Assert.Equal(0, nodes[0].TypingBeaconsSentForTests);
            Assert.All(rooms, r => Assert.Empty(r.Typing));
        }
        finally { foreach (var n in nodes) n.Dispose(); }
    }

    [Fact]
    public async Task Typing_in_a_direct_chat_shows_only_in_a_conversation_that_exists()
    {
        var hub = new InMemoryDiscoveryHub();
        var (a, b, ra, rb) = await Two(hub);
        using var _ = a; using var __ = b;

        var toBob = a.GetDirectChat(b.Id);
        toBob.SendTyping();
        await Task.Delay(500);
        // Bob has no conversation with Alice, and a beacon does not make one.
        Assert.DoesNotContain(b.StoredDirectChats, c => c.PeerId == a.Id);

        var fromAlice = b.GetDirectChat(a.Id);
        var shown = new TaskCompletionSource();
        fromAlice.TypingChanged += () => shown.TrySetResult();
        await Task.Delay(3100);
        toBob.SendTyping();
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fromAlice.IsTyping);
        await TestUtil.WaitFor(() => !fromAlice.IsTyping, 10_000);
    }
}
