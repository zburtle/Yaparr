using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Deleting a direct chat: its history goes on every device of the account and does not come back; the other person keeps theirs, and a new message starts it again.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class DeleteDirectChatTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly PeerIdentity _firstId = PeerIdentity.Generate();
    private readonly PeerIdentity _secondId;
    private readonly List<ChatNode> _nodes = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-dmdel-" + Guid.NewGuid().ToString("N"));

    public DeleteDirectChatTests() => _secondId = _firstId.CreateDevice();

    public void Dispose()
    {
        foreach (var n in _nodes) n.Dispose();
        _firstId.Dispose(); _secondId.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private ChatNode Node(string name, PeerIdentity? identity = null, string? dmDir = null)
    {
        var node = TestUtil.NewNode(_hub, name, identity: identity, directHistoryDirectory: dmDir);
        _nodes.Add(node);
        return node;
    }

    private string Dir(string name)
    {
        var dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<ChatRoom[]> MeetAsync(params ChatNode[] nodes)
    {
        var rooms = await Task.WhenAll(nodes.Select(n => n.JoinRoomAsync("lobby")));
        await TestUtil.WaitFor(() => rooms.All(r => r.Members.Count == nodes.Length - 1), 30_000);
        return rooms;
    }

    [Fact]
    public async Task A_deleted_chat_is_gone_on_both_your_devices_and_the_other_person_keeps_theirs()
    {
        var first = Node("alice", _firstId, Dir("first"));
        var second = Node("alice", _secondId, Dir("second"));
        var bob = Node("bob", dmDir: Dir("bob"));
        await MeetAsync(first, second, bob);
        await TestUtil.WaitFor(() => first.MyDevices.Count == 2 && second.MyDevices.Count == 2, 30_000);

        var toBob = await first.OpenDirectChatAsync(bob.AccountId);
        await toBob.SendAsync("hello bob");
        await TestUtil.WaitFor(() => bob.StoredDirectChats.Any(c => c.PeerId == first.AccountId && c.History.Count == 1)
            && second.StoredDirectChats.Any(c => c.PeerId == bob.AccountId && c.History.Count == 1), 30_000);
        var toAlice = bob.StoredDirectChats.Single(c => c.PeerId == first.AccountId);
        await toAlice.SendAsync("hi alice");
        await TestUtil.WaitFor(() => toBob.History.Count == 2 && second.GetDirectChat(bob.AccountId).History.Count == 2, 30_000);

        var deletedOnSecond = new TaskCompletionSource<DirectChat>(TaskCreationOptions.RunContinuationsAsynchronously);
        second.DirectChatDeleted += c => deletedOnSecond.TrySetResult(c);
        DirectChat? deletedHere = null;
        first.DirectChatDeleted += c => deletedHere = c;

        Assert.True(toBob.Delete());

        Assert.Equal(bob.AccountId, deletedHere?.PeerId);
        Assert.Empty(deletedHere!.History);
        Assert.DoesNotContain(first.StoredDirectChats, c => c.PeerId == bob.AccountId);
        var goneOnSecond = await deletedOnSecond.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(bob.AccountId, goneOnSecond.PeerId);
        Assert.Empty(goneOnSecond.History);
        Assert.DoesNotContain(second.StoredDirectChats, c => c.PeerId == bob.AccountId);
        // Bob's copy is his.
        Assert.Equal(2, toAlice.History.Count);

        // A new message from Bob starts the chat again, with only what came after.
        var again = new TaskCompletionSource<DirectChat>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.IncomingDirectChat += c => again.TrySetResult(c);
        await toAlice.SendAsync("still there?");
        var restarted = await again.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(bob.AccountId, restarted.PeerId);
        await TestUtil.WaitFor(() => restarted.History.Count == 1 && second.GetDirectChat(bob.AccountId).History.Count == 1, 30_000);
        Assert.Equal("still there?", Assert.Single(restarted.History).Text);
        Assert.Equal("still there?", Assert.Single(second.GetDirectChat(bob.AccountId).History).Text);
    }

    [Fact]
    public async Task A_device_that_was_off_deletes_the_chat_when_it_comes_back_and_does_not_hand_the_messages_back()
    {
        var firstDir = Dir("first");
        var secondDir = Dir("second");
        var first = Node("alice", _firstId, firstDir);
        var second = Node("alice", _secondId, secondDir);
        var bob = Node("bob", dmDir: Dir("bob"));
        await MeetAsync(first, second, bob);
        await TestUtil.WaitFor(() => first.MyDevices.Count == 2 && second.MyDevices.Count == 2, 30_000);

        var toBob = await first.OpenDirectChatAsync(bob.AccountId);
        await toBob.SendAsync("one");
        await toBob.SendAsync("two");
        await TestUtil.WaitFor(() => second.GetDirectChat(bob.AccountId).History.Count == 2, 30_000);

        // The second device is switched off, and the chat is deleted on the first meanwhile.
        second.Dispose();
        _nodes.Remove(second);
        await TestUtil.WaitFor(() => first.MyDevices.Count == 1, 30_000);
        Assert.True(toBob.Delete());
        Assert.Empty(first.GetDirectChat(bob.AccountId).History);

        // Back on: it still holds the messages until it meets the first device, then they go there too, and none of them reaches the first device again.
        var back = Node("alice", _secondId, secondDir);
        Assert.Equal(2, back.GetDirectChat(bob.AccountId).History.Count);
        await MeetAsync(first, back, bob);
        await TestUtil.WaitFor(() => back.GetDirectChat(bob.AccountId).History.Count == 0, 30_000);
        await Task.Delay(1500);
        Assert.Empty(first.GetDirectChat(bob.AccountId).History);
        Assert.DoesNotContain(back.StoredDirectChats, c => c.PeerId == bob.AccountId);
    }

    [Fact]
    public void Old_copies_of_a_deleted_chat_are_refused_and_newer_ones_kept()
    {
        var history = new DirectHistory(null, 100, TimeSpan.FromDays(30));
        var peer = new string('a', 64);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(history.TryAdd(new DirectRecord("1", peer, "bob", false, now - 5000, "old")));
        Assert.True(history.TryAdd(new DirectRecord("2", peer, "bob", false, now - 1000, "older reaction target")));

        var gone = history.DeleteUpTo(peer, now - 500);
        Assert.Equal(2, gone.Count);
        Assert.False(history.Any(peer));

        history.DeletedUpTo = p => p == peer ? now - 500 : 0;
        Assert.False(history.TryAdd(new DirectRecord("3", peer, "bob", false, now - 2000, "a copy from before")));
        Assert.True(history.TryAdd(new DirectRecord("4", peer, "bob", false, now, "new")));
        Assert.Equal("new", Assert.Single(history.Newest(peer, 10)).Text);
    }

    [Fact]
    public void The_chat_with_yourself_cannot_be_deleted()
    {
        var node = Node("alice", _firstId);
        Assert.False(node.NotesChat.Delete());
        Assert.False(node.DeleteDirectChat(node.Id));
    }
}
