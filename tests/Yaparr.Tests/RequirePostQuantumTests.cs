using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Transport;
using Yaparr.AppCore;

namespace Yaparr.Tests;

// The choice to connect only with post-quantum encryption.
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class RequirePostQuantumTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly List<ChatNode> _nodes = new();

    public void Dispose()
    {
        foreach (var n in _nodes) n.Dispose();
    }

    private ChatNode Node(string name, bool postQuantum = true, bool require = false)
    {
        var node = TestUtil.NewNode(_hub, name, network: new PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = postQuantum });
        node.RequirePostQuantum = require;
        _nodes.Add(node);
        return node;
    }

    private static bool Connected(ChatNode node, ChatNode other) => node.ConnectedPeers.Any(p => p.Id == other.Id);

    [Fact]
    public async Task An_older_version_is_turned_away_and_the_chat_says_so()
    {
        var strict = Node("strict", require: true);
        var old = Node("old", postQuantum: false);
        strict.Start(); old.Start();
        _ = strict.OpenDirectChatAsync(old.AccountId);
        var chat = strict.GetDirectChat(old.AccountId);
        await TestUtil.WaitFor(() => strict.GetNotUpdated(chat).Refused, 20_000);
        Assert.False(Connected(strict, old));
        Assert.Contains("aren't connected", NotUpdatedNotice.Text(strict.GetNotUpdated(chat)));
        await TestUtil.WaitFor(() => !Connected(old, strict), 20_000);

        strict.RequirePostQuantum = false;
        Assert.False(strict.GetNotUpdated(chat).Refused);
    }

    [Fact]
    public async Task Updated_versions_connect_as_usual()
    {
        var a = Node("a", require: true);
        var b = Node("b", require: true);
        a.Start(); b.Start();
        await a.OpenDirectChatAsync(b.AccountId).WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => Connected(a, b) && Connected(b, a), 10_000);
        Assert.False(a.GetNotUpdated(a.GetDirectChat(b.AccountId)).Refused);
    }

    [Fact]
    public async Task Turning_it_on_closes_a_connection_with_an_older_version()
    {
        var a = Node("a");
        var old = Node("old", postQuantum: false);
        a.Start(); old.Start();
        await a.OpenDirectChatAsync(old.AccountId).WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => Connected(a, old), 10_000);

        a.RequirePostQuantum = true;
        await TestUtil.WaitFor(() => !Connected(a, old) && !Connected(old, a), 20_000);
        Assert.True(a.GetNotUpdated(a.GetDirectChat(old.AccountId)).Refused);
    }
}
