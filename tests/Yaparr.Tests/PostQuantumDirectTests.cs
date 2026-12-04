using System.Text.Json;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

/// <summary>Post-quantum signatures on direct messages (docs/post-quantum-signatures.md, stage 3).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class PostQuantumDirectTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly PeerIdentity _aliceId = PeerIdentity.Generate();
    private readonly PeerIdentity _bobId = PeerIdentity.Generate();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-pqdm-" + Guid.NewGuid().ToString("N"));
    private readonly List<ChatNode> _nodes = new();

    public void Dispose()
    {
        foreach (var node in _nodes) node.Dispose();
        _aliceId.Dispose(); _bobId.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // Each keeps its conversations and what it remembers of others, so a restart is the same device again.
    private ChatNode Node(string name, PeerIdentity identity)
    {
        var node = TestUtil.NewNode(_hub, name, identity: identity, directHistoryDirectory: Path.Combine(_dir, name),
            accountStatePath: Path.Combine(_dir, name + ".account.json"), rolesDirectory: Path.Combine(_dir, name + ".roles"));
        _nodes.Add(node);
        node.Start();
        return node;
    }

    private void Stop(ChatNode node) { node.Dispose(); _nodes.Remove(node); }

    private static Task Verified(ChatNode at) => TestUtil.WaitFor(() => at.ConnectedPeers.Any(p => p.PostQuantumIdentity == PostQuantumIdentity.Verified), 20_000);

    private static ChatMessage? Find(DirectChat chat, string text) => chat.History.FirstOrDefault(m => m.Text == text);

    private static async Task<ChatMessage> Arrival(DirectChat chat, string text)
    {
        await TestUtil.WaitFor(() => Find(chat, text) != null, 30_000);
        return Find(chat, text)!;
    }

    private async Task<(ChatNode Alice, ChatNode Bob, DirectChat ToBob)> Talking()
    {
        var alice = Node("alice", _aliceId);
        var bob = Node("bob", _bobId);
        var chat = await alice.OpenDirectChatAsync(bob.AccountId).WaitAsync(TimeSpan.FromSeconds(20));
        await Verified(bob);
        return (alice, bob, chat);
    }

    [Fact]
    public async Task A_signed_message_arrives_unmarked_and_one_without_the_expected_signature_is_marked()
    {
        var (alice, bob, chat) = await Talking();
        await chat.SendAsync("signed");
        Assert.False((await Arrival(bob.GetDirectChat(alice.AccountId), "signed")).Unverified);

        alice.SignMessages = false;   // stands in for an earlier version
        await chat.SendAsync("unsigned");
        var atBob = bob.GetDirectChat(alice.AccountId);
        Assert.True((await Arrival(atBob, "unsigned")).Unverified);
        Assert.False(Find(atBob, "signed")!.Unverified);
    }

    [Fact]
    public async Task A_message_that_waited_for_its_reader_arrives_unmarked()
    {
        var (alice, bob, chat) = await Talking();
        await chat.SendAsync("hello");
        await Arrival(bob.GetDirectChat(alice.AccountId), "hello");
        Stop(bob);
        await TestUtil.WaitFor(() => !chat.IsConnected, 30_000);

        await chat.SendAsync("while you were away");
        var again = Node("bob", _bobId);
        await alice.OpenDirectChatAsync(again.AccountId).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False((await Arrival(again.GetDirectChat(alice.AccountId), "while you were away")).Unverified);
    }

    [Fact]
    public void The_store_keeps_signatures_and_the_mark_and_synced_history_keeps_the_mark()
    {
        var signatures = new[] { new PqSignature(new string('a', 64), "c2ln") };
        var peer = _bobId.AccountId.Value;
        var record = new DirectRecord("one", peer, "bob", false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "kept", Unverified: true);
        var key = DirectHistory.Key(record);

        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.False(JsonSerializer.Deserialize<DirectRecord>(JsonSerializer.Serialize(record, web), web)!.Unverified);

        foreach (var store in new IDirectHistoryStore[] { new MemoryHistoryStore(), new Yaparr.History.Sqlite.SqliteHistoryStore(null) })
        {
            Assert.True(store.AddDirect(key, record, null));
            Assert.True(store.DirectFind(peer, key)!.Unverified);

            store.SetDirectVerified(peer, key, signatures);
            var held = store.DirectFind(peer, key)!;
            Assert.False(held.Unverified);
            Assert.Equal(signatures, held.Pq);
            (store as IDisposable)?.Dispose();
        }

        var from = new MemoryHistoryStore();
        from.AddDirect(key, record with { Pq = signatures }, null);
        var name = HistoryPieces.Local(from).Keys.Single();
        var into = new MemoryHistoryStore();
        Assert.Equal(1, HistoryPieces.Take(into, name, HistoryPieces.Build(from, name)!));
        Assert.True(into.DirectFind(peer, key)!.Unverified);
        Assert.Null(into.DirectFind(peer, key)!.Pq);
    }
}
