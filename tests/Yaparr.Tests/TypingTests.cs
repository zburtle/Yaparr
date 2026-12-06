using System.Net;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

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

    [Fact]
    public async Task Typing_is_heard_only_by_direct_neighbours_and_never_passed_on()
    {
        const int count = 12;
        var hub = new InMemoryDiscoveryHub();
        var nodes = new List<ChatNode>();
        try
        {
            var rooms = new List<ChatRoom>();
            for (int i = 0; i < count; i++)
            {
                var n = new ChatNode(new ChatNodeOptions
                {
                    DisplayName = "n" + i,
                    TargetConnections = 3,
                    MaxConnections = 4,
                    DiscoveryFactory = mux => hub.CreateClient(new IPEndPoint(IPAddress.Loopback, mux.LocalPort)),
                    DiscoveryInterval = TimeSpan.FromMilliseconds(400),
                    MaintenanceInterval = TimeSpan.FromMilliseconds(200),
                    ShuffleInterval = TimeSpan.FromHours(1),
                    PresenceInterval = TimeSpan.FromMilliseconds(500),
                    Network = TestUtil.FastNetwork,
                });
                nodes.Add(n);
                rooms.Add(await n.JoinRoomAsync("ring"));
            }
            await TestUtil.WaitFor(() => rooms.All(r => r.Members.Count == count - 1), 60_000);
            await TestUtil.WaitFor(() => nodes.All(n => n.ConnectedPeers.Count >= 1), 15_000);

            // Connections come and go while the mesh settles, so the typist's neighbours are collected over the whole window rather than once.
            var everNeighbours = new HashSet<PeerId>();
            var seen = new HashSet<PeerId>();
            void Sample()
            {
                foreach (var p in nodes[0].ConnectedPeers) everNeighbours.Add(p.Id);
                for (int i = 1; i < count; i++)
                    if (rooms[i].Typing.Any(p => p.Id == nodes[0].Id)) seen.Add(nodes[i].Id);
            }
            rooms[0].SendTyping();
            long until = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < until) { Sample(); await Task.Delay(10); }

            Assert.NotEmpty(seen);
            // Whoever heard it was connected to the typist; it was not passed on to the rest.
            Assert.All(seen, id => Assert.Contains(id, everNeighbours));
            Assert.True(everNeighbours.Count < count - 1, "the test needs a node that is never a neighbour");
        }
        finally { foreach (var n in nodes) n.Dispose(); }
    }

    [Fact]
    public async Task Typing_to_a_person_reaches_each_of_their_devices_but_not_your_own_other_device()
    {
        var hub = new InMemoryDiscoveryHub();
        using var firstId = PeerIdentity.Generate();
        using var secondId = firstId.CreateDevice();
        using var desktop = TestUtil.NewNode(hub, "zach", identity: firstId);
        using var phone = TestUtil.NewNode(hub, "zach", identity: secondId);
        using var friend = TestUtil.NewNode(hub, "bob");
        var rd = await desktop.JoinRoomAsync("lobby");
        var rp = await phone.JoinRoomAsync("lobby");
        var rf = await friend.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => rd.Members.Count == 2 && rp.Members.Count == 2 && rf.Members.Count == 2);

        var fromFriend = await friend.OpenDirectChatAsync(desktop.AccountId);
        await fromFriend.SendAsync("hi");
        var dd = await desktop.OpenDirectChatAsync(friend.AccountId);
        var dp = await phone.OpenDirectChatAsync(friend.AccountId);
        await TestUtil.WaitFor(() => dd.History.Any() && dp.History.Any());

        fromFriend.SendTyping();
        await TestUtil.WaitFor(() => dd.IsTyping && dp.IsTyping);

        // The friend's chat with Zach does not show Zach's own devices to each other as typing in the notes chat.
        var notes = desktop.NotesChat;
        dp.SendTyping();
        await Task.Delay(500);
        Assert.False(notes.IsTyping);
    }
}

public class TypingTextTests
{
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("Ann is typing…", new[] { "Ann" })]
    [InlineData("Ann and Bo are typing…", new[] { "Ann", "Bo" })]
    [InlineData("Ann, Bo and Cy are typing…", new[] { "Ann", "Bo", "Cy" })]
    [InlineData("Several people are typing…", new[] { "Ann", "Bo", "Cy", "Di" })]
    public void Says_who_is_typing(string expected, string[] names) => Assert.Equal(expected, TypingText.For(names));
}
