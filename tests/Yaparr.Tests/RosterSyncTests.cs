using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Who is offered a room's new secret, on an owner with two devices.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class RosterSyncTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly PeerIdentity _firstId = PeerIdentity.Generate();
    private readonly PeerIdentity _secondId;
    private readonly List<IDisposable> _nodes = new();

    public RosterSyncTests() => _secondId = _firstId.CreateDevice();

    public void Dispose()
    {
        foreach (var n in _nodes) n.Dispose();
        _firstId.Dispose(); _secondId.Dispose();
    }

    private ChatNode Node(string name, PeerIdentity? identity = null, IReadOnlyList<AccountEntry>? entries = null)
    {
        var node = TestUtil.NewNode(_hub, name, identity: identity, accountEntries: entries);
        _nodes.Add(node);
        return node;
    }

    private static void Seen(ChatRoom room, ChatNode person, long afterLeft)
    {
        lock (room.RosterGate)
        {
            var entry = room.Roster[person.AccountId.Value];
            room.Roster[person.AccountId.Value] = entry with { LastSeen = entry.LeftAt + afterLeft };
        }
    }

    private static RotationCandidate? Candidate(ChatRoom room, ChatNode person) => room.RotationCandidates.FirstOrDefault(c => c.Account == person.AccountId);

    [Fact]
    public async Task Your_other_device_learns_who_was_in_the_room_while_it_was_off()
    {
        var first = Node("alice", _firstId);
        var key = RoomKey.Generate(first.AccountId);
        var mine = await first.JoinRoomAsync(key, "lobby");

        var bob = Node("bob");
        await bob.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => Candidate(mine, bob) != null, 30_000);
        bob.Dispose();
        await TestUtil.WaitFor(() => mine.Members.Count == 0, 30_000);

        var second = Node("alice", _secondId);
        var other = await second.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");

        await TestUtil.WaitFor(() => Candidate(other, bob) != null, 30_000);
        Assert.Equal("bob", Candidate(other, bob)!.Name);
        Assert.False(Candidate(other, bob)!.Online);
        Assert.False(Candidate(other, bob)!.LeftOut);
    }

    [Fact]
    public async Task Someone_left_out_is_marked_so_on_both_devices_until_they_are_seen_again()
    {
        var first = Node("alice", _firstId);
        // Linked as the apps link a device: with the account's signing key, or each would make its own and bob could expect the other one.
        var second = Node("alice", _secondId, first.PostQuantumKeyEntries());
        var bob = Node("bob");
        var carol = Node("carol");
        var key = RoomKey.Generate(first.AccountId);
        var mine = await first.JoinRoomAsync(key, "lobby");
        var other = await second.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var bobs = await bob.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var carols = await carol.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => Candidate(mine, bob) != null && Candidate(mine, carol) != null && Candidate(other, carol) != null, 30_000);

        var invite = mine.RotateSecret(new[] { bob.AccountId });

        await TestUtil.WaitFor(() => other.Invite == invite && bobs.Invite == invite, 30_000);
        await TestUtil.WaitFor(() => Candidate(mine, carol) is { LeftOut: true } && Candidate(other, carol) is { LeftOut: true }, 30_000);
        Assert.False(Candidate(mine, bob)!.LeftOut);
        Assert.False(Candidate(other, bob)!.LeftOut);
        Assert.NotEqual(invite, carols.Invite);

        // A device that had not yet taken the new secret could see them just after it was replaced: that is not them being back.
        Seen(mine, carol, afterLeft: 1_000);
        Assert.True(Candidate(mine, carol)!.LeftOut);
        Seen(mine, carol, afterLeft: ChatNode.SeenUnderOldSecretMs + 1);
        Assert.False(Candidate(mine, carol)!.LeftOut);
        Seen(mine, carol, afterLeft: 0);

        // Handed the new invite after all, they are one of the room again.
        await carol.JoinRoomAsync(RoomKey.Parse(invite), "lobby");
        await TestUtil.WaitFor(() => Candidate(mine, carol) is { LeftOut: false, Online: true }, 30_000);
    }
}
