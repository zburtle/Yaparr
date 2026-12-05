using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

// The second secret of a direct conversation: only ever sent over post-quantum connections, and written to once the other side has shown that it holds it.
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class MailboxSecretTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly PeerIdentity _aliceId = PeerIdentity.Generate();
    private readonly PeerIdentity _bobId = PeerIdentity.Generate();
    private readonly List<ChatNode> _nodes = new();

    public void Dispose()
    {
        foreach (var n in _nodes) n.Dispose();
        _aliceId.Dispose();
        _bobId.Dispose();
    }

    private ChatNode Node(string name, PeerIdentity identity, bool postQuantum = true, IReadOnlyList<AccountEntry>? entries = null, InMemoryDiscoveryHub? hub = null)
    {
        var node = TestUtil.NewNode(hub ?? _hub, name, identity: identity, accountEntries: entries,
            network: new PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = postQuantum });
        node.MailboxEnabled = true;
        node.MailboxWait = TimeSpan.Zero;
        _nodes.Add(node);
        return node;
    }

    private void Gone(ChatNode node) { _nodes.Remove(node); node.Dispose(); }

    private static string? Value(ChatNode node, string key) => node.AccountEntries.FirstOrDefault(e => e.Key == key && !e.Deleted)?.Value;

    private static bool Agreed(ChatNode node, PeerIdentity other) => Value(node, "dm2:" + other.AccountId.Value) is { } v && !v.StartsWith('?');

    private static async Task<DirectChat> Talk(ChatNode from, ChatNode to, string text)
    {
        var chat = await from.OpenDirectChatAsync(to.AccountId).WaitAsync(TimeSpan.FromSeconds(10));
        await chat.SendAsync(text);
        await TestUtil.WaitFor(() => to.GetDirectChat(from.AccountId).History.Any(m => m.Text == text), 20_000);
        return chat;
    }

    private sealed class Server : IMailboxTransport
    {
        public readonly List<(string Box, MailboxItemWire Item)> Items = new();

        public Task PostAsync(string mailboxId, IReadOnlyList<MailboxPost> posts, CancellationToken cancel = default)
        {
            foreach (var p in posts) Items.Add((mailboxId, new MailboxItemWire(p.ItemId, p.Body, 0, Items.Count + 1)));
            return Task.CompletedTask;
        }

        public Task<MailboxPullResult> PullAsync(string mailboxId, long since, CancellationToken cancel = default)
        {
            var newer = Items.Where(i => i.Box == mailboxId && i.Item.Cursor > since).Select(i => i.Item).ToList();
            return Task.FromResult(new MailboxPullResult(newer.Count > 0 ? newer[^1].Cursor : since, false, newer));
        }
    }

    [Fact]
    public async Task Two_updated_people_agree_a_second_secret_and_lock_what_they_leave_with_it()
    {
        var alice = Node("alice", _aliceId);
        var bob = Node("bob", _bobId);
        alice.Start(); bob.Start();
        var chat = await Talk(alice, bob, "hello");
        await TestUtil.WaitFor(() => Agreed(alice, _bobId) && Agreed(bob, _aliceId), 10_000);
        var first = Value(alice, "dm:" + _bobId.AccountId.Value);
        var second = Value(alice, "dm2:" + _bobId.AccountId.Value);
        Assert.Equal(second, Value(bob, "dm2:" + _aliceId.AccountId.Value));
        Assert.NotEqual(first, second);
        Assert.All(alice.AccountEntries.Where(e => e.Key.StartsWith("dm2:")), e => Assert.True(ChatNode.IsCloudEntry(e)));

        var entries = bob.AccountEntries;
        // What was written while Bob was there is not left; taking now drops it from the queue.
        Assert.Empty(alice.TakeMailboxPosts(10));
        Gone(bob);
        await TestUtil.WaitFor(() => !chat.IsConnected, 30_000);
        await chat.SendAsync("while you were away");
        var server = new Server();
        Assert.Equal(1, (await new MailboxSync(alice, server, new MailboxCursors()).SyncAsync()).Posted);

        // Someone who worked out only the first secret finds nothing to read.
        var withFirstOnly = Node("bob", _bobId, entries: entries.Where(e => !e.Key.StartsWith("dm2:")).ToList(), hub: new InMemoryDiscoveryHub());
        Assert.Equal(0, (await new MailboxSync(withFirstOnly, server, new MailboxCursors()).SyncAsync()).Received);
        var bob2 = Node("bob", _bobId, entries: entries, hub: new InMemoryDiscoveryHub());
        Assert.Equal(1, (await new MailboxSync(bob2, server, new MailboxCursors()).SyncAsync()).Received);
    }

    [Fact]
    public async Task Without_post_quantum_keys_there_is_only_the_first_secret_and_a_later_connection_with_them_adds_the_second()
    {
        var alice = Node("alice", _aliceId, postQuantum: false);
        var bob = Node("bob", _bobId, postQuantum: false);
        alice.Start(); bob.Start();
        await Talk(alice, bob, "hello");
        await TestUtil.WaitFor(() => Value(bob, "dm:" + _aliceId.AccountId.Value) != null, 10_000);
        Assert.Null(Value(alice, "dm2:" + _bobId.AccountId.Value));
        Assert.Null(Value(bob, "dm2:" + _aliceId.AccountId.Value));
        var aliceEntries = alice.AccountEntries;
        var bobEntries = bob.AccountEntries;
        Gone(alice);
        Gone(bob);

        // Both updated: meeting is enough, nobody has to write anything.
        var hub = new InMemoryDiscoveryHub();
        var alice2 = Node("alice", _aliceId, entries: aliceEntries, hub: hub);
        var bob2 = Node("bob", _bobId, entries: bobEntries, hub: hub);
        alice2.Start(); bob2.Start();
        await alice2.OpenDirectChatAsync(bob2.AccountId).WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => Agreed(alice2, _bobId) && Agreed(bob2, _aliceId), 10_000);
        Assert.Equal(Value(alice2, "dm2:" + _bobId.AccountId.Value), Value(bob2, "dm2:" + _aliceId.AccountId.Value));
    }

    [Fact]
    public async Task A_secret_the_other_side_has_not_taken_is_read_but_not_written_to()
    {
        var alice = Node("alice", _aliceId);
        var bob = Node("bob", _bobId);
        alice.Start(); bob.Start();
        await Talk(alice, bob, "hello");
        await TestUtil.WaitFor(() => Agreed(alice, _bobId), 10_000);
        var entries = alice.AccountEntries;
        var bobEntries = bob.AccountEntries.Where(e => !e.Key.StartsWith("dm2:")).ToList();
        Gone(alice);
        Gone(bob);

        // As things stand when the other person never answered the offer (an older version ignores it).
        var offered = entries.Select(e => e.Key.StartsWith("dm2:") ? e with { Value = "?" + e.Value } : e).ToList();
        var hub = new InMemoryDiscoveryHub();
        var alice2 = Node("alice", _aliceId, entries: offered, hub: hub);
        var old = Node("bob", _bobId, postQuantum: false, entries: bobEntries, hub: hub);
        Assert.Equal(2, alice2.MailboxIds().Count);
        var firstMailbox = Assert.Single(old.MailboxIds());
        alice2.Start(); old.Start();
        var chat = await Talk(alice2, old, "hello again");
        Assert.False(Agreed(alice2, _bobId));
        Assert.Empty(alice2.TakeMailboxPosts(10));
        Gone(old);
        await TestUtil.WaitFor(() => !chat.IsConnected, 30_000);

        await chat.SendAsync("still readable");
        var server = new Server();
        await new MailboxSync(alice2, server, new MailboxCursors()).SyncAsync();
        Assert.Equal(firstMailbox, Assert.Single(server.Items).Box);
    }

    [Fact]
    public async Task Your_own_device_gets_the_second_secret_only_over_a_post_quantum_connection()
    {
        var alice = Node("alice", _aliceId);
        var bob = Node("bob", _bobId);
        alice.Start(); bob.Start();
        await Talk(alice, bob, "hello");
        await TestUtil.WaitFor(() => Agreed(alice, _bobId), 10_000);
        Gone(bob);

        using var device = _aliceId.CreateDevice();
        var old = Node("alice", device, postQuantum: false);
        old.Start();
        await TestUtil.WaitFor(() => Value(old, "dm:" + _bobId.AccountId.Value) != null, 20_000);
        Assert.Null(Value(old, "dm2:" + _bobId.AccountId.Value));

        using var another = _aliceId.CreateDevice();
        var updated = Node("alice", another);
        updated.Start();
        await TestUtil.WaitFor(() => Agreed(updated, _bobId), 20_000);
    }
}
