using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Read receipts in direct chats: off by default, shown only when both people have them on, caught up on connecting, and taken back when turned off.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class ReadReceiptTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly List<ChatNode> _nodes = new();
    private readonly PeerIdentity _aliceId = PeerIdentity.Generate();
    private readonly PeerIdentity _phoneId;

    public ReadReceiptTests() => _phoneId = _aliceId.CreateDevice();

    public void Dispose()
    {
        foreach (var n in _nodes) n.Dispose();
        _aliceId.Dispose(); _phoneId.Dispose();
    }

    private ChatNode Node(string name, PeerIdentity? identity = null)
    {
        var node = TestUtil.NewNode(_hub, name, identity: identity);
        _nodes.Add(node);
        return node;
    }

    private static async Task<ChatRoom[]> MeetAsync(params ChatNode[] nodes)
    {
        var rooms = await Task.WhenAll(nodes.Select(n => n.JoinRoomAsync("lobby")));
        await TestUtil.WaitFor(() => rooms.All(r => r.Members.Count == nodes.Length - 1), 30_000);
        return rooms;
    }

    // Alice writes to Bob and Bob reads it.
    private static async Task<(DirectChat ToBob, DirectChat ToAlice)> AliceWritesAndBobReadsAsync(ChatNode alice, ChatNode bob)
    {
        var toBob = await alice.OpenDirectChatAsync(bob.AccountId);
        await toBob.SendAsync("hello bob");
        await TestUtil.WaitFor(() => bob.StoredDirectChats.Any(c => c.PeerId == alice.AccountId && c.History.Count == 1), 30_000);
        var toAlice = bob.StoredDirectChats.Single(c => c.PeerId == alice.AccountId);
        toAlice.MarkRead();
        return (toBob, toAlice);
    }

    [Fact]
    public async Task Receipts_are_off_by_default_and_nothing_is_shown()
    {
        var alice = Node("alice");
        var bob = Node("bob");
        await MeetAsync(alice, bob);
        Assert.False(alice.ReadReceipts);
        var (toBob, _) = await AliceWritesAndBobReadsAsync(alice, bob);
        await Task.Delay(1500);
        Assert.Null(toBob.TheyReadUpTo);
    }

    [Fact]
    public async Task With_both_on_the_writer_sees_how_far_the_reader_got()
    {
        var alice = Node("alice");
        var bob = Node("bob");
        await MeetAsync(alice, bob);
        alice.SetReadReceipts(true);
        bob.SetReadReceipts(true);
        var (toBob, _) = await AliceWritesAndBobReadsAsync(alice, bob);
        var sent = Assert.Single(toBob.History);
        await TestUtil.WaitFor(() => toBob.TheyReadUpTo is { } upTo && upTo >= sent.Timestamp, 30_000);
    }

    [Fact]
    public async Task Only_the_writer_on_shows_nothing_since_the_reader_does_not_send()
    {
        var alice = Node("alice");
        var bob = Node("bob");
        await MeetAsync(alice, bob);
        alice.SetReadReceipts(true);
        var (toBob, _) = await AliceWritesAndBobReadsAsync(alice, bob);
        await Task.Delay(1500);
        Assert.Null(toBob.TheyReadUpTo);
    }

    [Fact]
    public async Task Only_the_reader_on_shows_nothing_to_a_writer_who_does_not_show_theirs()
    {
        var alice = Node("alice");
        var bob = Node("bob");
        await MeetAsync(alice, bob);
        bob.SetReadReceipts(true);
        var (toBob, _) = await AliceWritesAndBobReadsAsync(alice, bob);
        await Task.Delay(1500);
        Assert.Null(toBob.TheyReadUpTo);
    }

    [Fact]
    public async Task Turning_it_on_later_tells_the_other_person_at_once_and_turning_it_off_takes_it_back()
    {
        var alice = Node("alice");
        var bob = Node("bob");
        await MeetAsync(alice, bob);
        alice.SetReadReceipts(true);
        var (toBob, _) = await AliceWritesAndBobReadsAsync(alice, bob);
        Assert.Null(toBob.TheyReadUpTo);

        bob.SetReadReceipts(true);
        await TestUtil.WaitFor(() => toBob.TheyReadUpTo != null, 30_000);

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        toBob.TheyReadChanged += () => { if (toBob.TheyReadUpTo == null) changed.TrySetResult(); };
        bob.SetReadReceipts(false);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(toBob.TheyReadUpTo);
    }

    [Fact]
    public async Task The_setting_is_the_same_on_all_your_devices()
    {
        var alice = Node("alice", _aliceId);
        var phone = Node("alice", _phoneId);
        await MeetAsync(alice, phone);
        await TestUtil.WaitFor(() => alice.MyDevices.Count == 2 && phone.MyDevices.Count == 2, 30_000);
        alice.SetReadReceipts(true);
        await TestUtil.WaitFor(() => phone.ReadReceipts, 30_000);
        phone.SetReadReceipts(false);
        await TestUtil.WaitFor(() => !alice.ReadReceipts, 30_000);
    }
}
