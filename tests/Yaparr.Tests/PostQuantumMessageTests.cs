using System.Text.Json;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Post-quantum signatures on room messages (docs/post-quantum-signatures.md, stage 3).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class PostQuantumMessageTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly PeerIdentity _writer = PeerIdentity.Generate();

    public void Dispose() => _writer.Dispose();

    private ChatNode Writer(bool postQuantum = true) => TestUtil.NewNode(_hub, "writer", identity: PeerIdentity.Import(_writer.Export()),
        network: new PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = postQuantum });

    private static List<ChatMessage> Collect(ChatRoom room)
    {
        var got = new List<ChatMessage>();
        room.MessageReceived += m => { lock (got) got.Add(m); };
        return got;
    }

    private static ChatMessage? Find(List<ChatMessage> got, string text) { lock (got) return got.FirstOrDefault(m => m.Text == text); }

    private static async Task<ChatMessage> Arrival(List<ChatMessage> got, string text, int timeoutMs = 20_000)
    {
        await TestUtil.WaitFor(() => Find(got, text) != null, timeoutMs);
        return Find(got, text)!;
    }

    private static Task Together(ChatRoom a, ChatRoom b) => TestUtil.WaitFor(() => a.Members.Count > 0 && b.Members.Count > 0, 20_000);

    private static Task Verified(ChatNode at) => TestUtil.WaitFor(() => at.ConnectedPeers.Any(p => p.PostQuantumIdentity == PostQuantumIdentity.Verified), 15_000);

    [Fact]
    public async Task A_signed_message_arrives_unmarked_and_is_still_unmarked_when_read_again()
    {
        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        var got = Collect(rb);
        using var writer = Writer();
        var rw = await writer.JoinRoomAsync("lobby");
        await Together(rw, rb);
        await Verified(bob);

        await rw.SendAsync("hello");
        Assert.False((await Arrival(got, "hello")).Unverified);
        Assert.False(rb.GetHistory().Single(m => m.Text == "hello").Unverified);
    }

    [Fact]
    public async Task An_unsigned_message_is_marked_only_from_someone_whose_key_is_known()
    {
        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        var got = Collect(rb);

        // Before their key was ever seen, an older version's message is like any other.
        using (var old = Writer(postQuantum: false))
        {
            var ro = await old.JoinRoomAsync("lobby");
            await Together(ro, rb);
            await ro.SendAsync("before");
            Assert.False((await Arrival(got, "before")).Unverified);
        }
        await TestUtil.WaitFor(() => bob.ConnectedPeers.Count == 0, 20_000);

        using (var writer = Writer())
        {
            var rw = await writer.JoinRoomAsync("lobby");
            await Together(rw, rb);
            await Verified(bob);
        }
        await TestUtil.WaitFor(() => bob.ConnectedPeers.Count == 0, 20_000);

        // The same person on a version that does not sign: kept, and marked. The one sent before stays as it was.
        using var again = Writer(postQuantum: false);
        var ra = await again.JoinRoomAsync("lobby");
        await Together(ra, rb);
        // Their hello says they take signatures, and what they send is signed: stand in for an earlier version by signing nothing they write.
        again.SignMessages = false;
        await ra.SendAsync("after");
        Assert.True((await Arrival(got, "after")).Unverified);
        Assert.False(rb.GetHistory().Single(m => m.Text == "before").Unverified);
        Assert.True(rb.GetHistory().Single(m => m.Text == "after").Unverified);
    }

    [Fact]
    public async Task A_full_window_of_signed_history_catches_up_without_anything_dropped()
    {
        using var writer = Writer();
        var rw = await writer.JoinRoomAsync("lobby");
        for (int i = 0; i < 500; i++) await rw.SendAsync($"message {i}");

        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        var got = Collect(rb);
        await TestUtil.WaitFor(() => { lock (got) return got.Count == 500; }, 60_000);
        lock (got) Assert.DoesNotContain(got, m => m.Unverified);
    }

    [Fact]
    public void The_store_keeps_signatures_and_the_mark_and_a_signed_copy_clears_it()
    {
        var signatures = new[] { new PqSignature(new string('a', 64), "c2ln") };
        var message = SignedMessage.Create(_writer, "room", "writer", "kept") with { Unverified = true };
        foreach (var store in new IChatHistoryStore[] { new MemoryHistoryStore(), new Yaparr.History.Sqlite.SqliteHistoryStore(null) })
        {
            var key = SignedMessage.Key(message);
            Assert.True(store.Add("room", key, message, null));
            var held = store.Find("room", new[] { key }).Single();
            Assert.True(held.Unverified);
            Assert.Null(held.Pq);

            store.SetVerified("room", key, signatures);
            held = store.Find("room", new[] { key }).Single();
            Assert.False(held.Unverified);
            Assert.Equal(signatures, held.Pq);
            (store as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void The_mark_is_never_taken_from_the_wire_and_synced_history_keeps_it()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var message = SignedMessage.Create(_writer, "room", "writer", "kept") with { Unverified = true };
        Assert.False(JsonSerializer.Deserialize<StoredMessage>(JsonSerializer.Serialize(message, web), web)!.Unverified);
        Assert.DoesNotContain("\"pq\"", JsonSerializer.Serialize(message, web));

        var from = new MemoryHistoryStore();
        from.Add("room", SignedMessage.Key(message), message with { Pq = new[] { new PqSignature(new string('a', 64), "c2ln") } }, null);
        var name = HistoryPieces.Local(from).Keys.Single();
        var into = new MemoryHistoryStore();
        Assert.Equal(1, HistoryPieces.Take(into, name, HistoryPieces.Build(from, name)!));
        var held = into.Find("room", new[] { SignedMessage.Key(message) }).Single();
        Assert.True(held.Unverified);
        Assert.Null(held.Pq);   // signatures are not kept in sync
    }
}
