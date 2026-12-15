using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

/// <summary>Chat messages are sent compressed to those who say they read them, and as they were to those who do not.</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class CompressedMessageTests
{
    private readonly InMemoryDiscoveryHub _hub = new();

    private ChatNode Node(string name, bool compress = true)
    {
        var node = new ChatNode(new ChatNodeOptions
        {
            DisplayName = name,
            DiscoveryFactory = mux => _hub.CreateClient(new IPEndPoint(IPAddress.Loopback, mux.LocalPort)),
            DiscoveryInterval = TimeSpan.FromMilliseconds(400),
            MaintenanceInterval = TimeSpan.FromMilliseconds(100),
            Network = TestUtil.FastNetwork,
        }) { CompressMessages = compress };
        node.Start();
        return node;
    }

    private static async Task<string> Exchange(ChatNode alice, ChatNode bob)
    {
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1, 20_000);
        var got = new TaskCompletionSource<string>();
        rb.MessageReceived += m => got.TrySetResult(m.Text);
        var text = string.Join(' ', Enumerable.Repeat("a long message that says the same thing again and again", 20));
        await ra.SendAsync(text);
        Assert.Equal(text, await got.Task.WaitAsync(TimeSpan.FromSeconds(20)));
        return text;
    }

    [Fact]
    public async Task A_message_between_two_current_versions_is_compressed_and_arrives_whole()
    {
        using var alice = Node("alice");
        using var bob = Node("bob");
        await Exchange(alice, bob);
        Assert.True(alice.CompressedFramesSent > 0);
    }

    [Fact]
    public async Task A_message_to_an_earlier_version_is_sent_as_it_was()
    {
        using var alice = Node("alice");
        using var old = Node("old", compress: false);
        await Exchange(alice, old);
        Assert.Equal(0, alice.CompressedFramesSent);
    }
}
