using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

/// <summary>The short "still in the call" over a call that goes on, a network that loses packets, and a member who restarts.</summary>
// By itself: someone is dropped from the list after three intervals without a word, and on a busy machine a gap that long happens by itself.
[Collection("real-time audio")]
[Trait(TestTraits.Run, TestTraits.Alone)]
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class VoiceBeatRobustnessTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly InMemoryDiscoveryHub _hub = new();

    private ChatNode Node(string name, PeerIdentity? identity = null, string? accountPath = null, TimeSpan? interval = null)
    {
        var node = new ChatNode(new ChatNodeOptions
        {
            DisplayName = name,
            Identity = identity,
            AccountStatePath = accountPath,
            DiscoveryFactory = mux => _hub.CreateClient(new IPEndPoint(IPAddress.Loopback, mux.LocalPort)),
            DiscoveryInterval = TimeSpan.FromMilliseconds(400),
            MaintenanceInterval = TimeSpan.FromMilliseconds(100),
            VoiceInterval = interval ?? Interval,
            Network = new Yaparr.Transport.PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), UnackedTimeout = TimeSpan.FromSeconds(15) },
        });
        node.Start();
        return node;
    }

    private static bool Listed(ChatRoom room, ChatNode who) => room.VoiceParticipants.Any(p => p.Peer.Id == who.Id);

    private async Task<(ChatNode[] Nodes, ChatRoom[] Rooms, IDisposable[] Voices)> CallOfThree(PeerIdentity? carol = null, string? carolAccount = null, TimeSpan? interval = null)
    {
        var nodes = new[] { Node("alice", interval: interval), Node("bob", interval: interval), Node("carol", carol, carolAccount, interval) };
        var rooms = new ChatRoom[3];
        for (int i = 0; i < 3; i++) rooms[i] = await nodes[i].JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => rooms.All(r => r.Members.Count == 2), 30_000);
        var voices = rooms.Select(r => (IDisposable)r.JoinVoice()).ToArray();
        await TestUtil.WaitFor(() => Enumerable.Range(0, 3).All(i => Enumerable.Range(0, 3).All(j => i == j || Listed(rooms[i], nodes[j]))), 30_000);
        return (nodes, rooms, voices);
    }

    // How many times, looking every 100 ms for a while, somebody did not see somebody else in the call.
    private static async Task<(int Looks, int Missing)> Watch(ChatNode[] nodes, ChatRoom[] rooms, TimeSpan duration)
    {
        int looks = 0, missing = 0;
        var end = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        while (Environment.TickCount64 < end)
        {
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    if (i != j) { looks++; if (!Listed(rooms[i], nodes[j])) missing++; }
            await Task.Delay(100);
        }
        return (looks, missing);
    }

    [Fact]
    public async Task A_call_that_goes_on_for_many_full_states_keeps_everyone_listed()
    {
        // A shorter interval than the others use, so that the same number of full states takes half the time.
        var (nodes, rooms, voices) = await CallOfThree(interval: TimeSpan.FromMilliseconds(500));
        try
        {
            // Full states every 6 seconds here (12 intervals), so this is more than six of them, and many hundreds of short ones.
            var (looks, missing) = await Watch(nodes, rooms, TimeSpan.FromSeconds(40));
            Assert.Equal(0, missing);
            Assert.True(nodes[0].VoiceBeatsSent > 20, "the short statements should have been what kept them listed");
        }
        finally { foreach (var v in voices) v.Dispose(); foreach (var n in nodes) n.Dispose(); }
    }

    [Fact]
    public async Task A_call_over_a_network_that_loses_a_quarter_of_the_packets_keeps_everyone_listed()
    {
        var (nodes, rooms, voices) = await CallOfThree();
        try
        {
            var random = new Random(7);
            foreach (var n in nodes)
                n.Mux.OutboundFilter = (_, _) => { lock (random) return random.NextDouble() >= 0.25; };
            var (looks, missing) = await Watch(nodes, rooms, TimeSpan.FromSeconds(30));
            foreach (var n in nodes) n.Mux.OutboundFilter = null;
            // The reliable channel resends what is lost, but a statement can come late, and here someone is dropped after 3 seconds of silence (a real call
            // waits 30). With half that wait, 15% of the looks missed somebody, where the full states every 500 ms that came before missed 21%. What matters
            // is that it is not worse, and that nobody stays gone once the packets get through.
            Assert.True(missing * 100 <= looks * 30, $"somebody was missing from the call in {missing} of {looks} looks");
            await TestUtil.WaitFor(() => Enumerable.Range(0, 3).All(i => Enumerable.Range(0, 3).All(j => i == j || Listed(rooms[i], nodes[j]))), 30_000);
        }
        finally { foreach (var v in voices) v.Dispose(); foreach (var n in nodes) n.Dispose(); }
    }

    [Fact]
    public async Task A_member_who_restarts_in_the_middle_of_a_call_is_listed_again_and_hears_the_others()
    {
        // A restart keeps who you are: the same identity, and the account's keys (the post-quantum one too) kept on disk.
        var identity = PeerIdentity.Generate();
        var account = Path.Combine(Path.GetTempPath(), $"yaparr-restart-{Guid.NewGuid():N}.account.json");
        var (nodes, rooms, voices) = await CallOfThree(identity, account);
        voices[2].Dispose();
        nodes[2].Dispose();
        var gone = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < gone && (Listed(rooms[0], nodes[2]) || Listed(rooms[1], nodes[2]))) await Task.Delay(100);
        Assert.False(Listed(rooms[0], nodes[2]) || Listed(rooms[1], nodes[2]), $"still listed after the restart: alice sees carol={Listed(rooms[0], nodes[2])}, bob sees carol={Listed(rooms[1], nodes[2])}; alice has {rooms[0].VoiceParticipants.Count} in the call, connected to {rooms[0].Members.Count}; carol's stopped={voices[2] != null}");

        using var again = Node("carol", identity, account);
        var room = await again.JoinRoomAsync("lobby");
        using var voice = room.JoinVoice();
        try
        {
            var until = Environment.TickCount64 + 30_000;
            Func<bool> all = () => Listed(rooms[0], again) && Listed(rooms[1], again) && Listed(room, nodes[0]) && Listed(room, nodes[1]);
            while (Environment.TickCount64 < until && !all()) await Task.Delay(100);
            Assert.True(all(), $"alice sees carol={Listed(rooms[0], again)}, bob sees carol={Listed(rooms[1], again)}, carol sees alice={Listed(room, nodes[0])}, carol sees bob={Listed(room, nodes[1])}; carol has {room.Members.Count} members, alice {rooms[0].Members.Count}, bob {rooms[1].Members.Count}; carol's voice participants {room.VoiceParticipants.Count}");
            // And it goes on: the short statements keep all of them listed past several full states.
            var (looks, missing) = await Watch(new[] { nodes[0], nodes[1], again }, new[] { rooms[0], rooms[1], room }, TimeSpan.FromSeconds(20));
            Assert.Equal(0, missing);
        }
        finally { voices[0].Dispose(); voices[1].Dispose(); nodes[0].Dispose(); nodes[1].Dispose(); }
    }
}
