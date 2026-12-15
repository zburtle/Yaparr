using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

/// <summary>The short "still in the call" that stands for a voice state while nothing changes.</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class VoiceBeatTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);
    // Someone is dropped from the list after three intervals without a word, so well past that.
    private static readonly TimeSpan PastLifetime = Interval * 8;

    private readonly InMemoryDiscoveryHub _hub = new();

    private ChatNode Node(string name, bool takesBeats = true)
    {
        var node = new ChatNode(new ChatNodeOptions
        {
            DisplayName = name,
            DiscoveryFactory = mux => _hub.CreateClient(new IPEndPoint(IPAddress.Loopback, mux.LocalPort)),
            DiscoveryInterval = TimeSpan.FromMilliseconds(400),
            MaintenanceInterval = TimeSpan.FromMilliseconds(100),
            VoiceInterval = Interval,
            Network = TestUtil.FastNetwork,
        }) { ShortVoiceStates = takesBeats };
        node.Start();
        return node;
    }

    private static VoiceParticipant? InVoice(ChatRoom room, ChatNode who) => room.VoiceParticipants.FirstOrDefault(p => p.Peer.Id == who.Id);

    [Fact]
    public async Task Someone_stays_listed_on_short_statements_and_changes_still_arrive()
    {
        using var alice = Node("alice");
        using var bob = Node("bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1, 20_000);
        using var voice = ra.JoinVoice();
        await TestUtil.WaitFor(() => InVoice(rb, alice) != null, 20_000);

        await TestUtil.WaitFor(() => alice.VoiceBeatsSent > 0, 20_000);
        await Task.Delay(PastLifetime);
        Assert.NotNull(InVoice(rb, alice));

        voice.Muted = true;
        await TestUtil.WaitFor(() => InVoice(rb, alice)?.Muted == true, 20_000);
        voice.Leave();
        await TestUtil.WaitFor(() => InVoice(rb, alice) == null, 20_000);
    }

    [Fact]
    public async Task With_an_earlier_version_in_the_room_the_full_state_goes_as_before()
    {
        using var alice = Node("alice");
        using var bob = Node("bob");
        using var old = Node("old", takesBeats: false);
        var rooms = new List<ChatRoom>();
        foreach (var n in new[] { alice, bob, old }) rooms.Add(await n.JoinRoomAsync("lobby"));
        await TestUtil.WaitFor(() => rooms.All(r => r.Members.Count == 2), 20_000);
        using var voice = rooms[0].JoinVoice();
        await TestUtil.WaitFor(() => InVoice(rooms[2], alice) != null, 20_000);

        await Task.Delay(PastLifetime);
        Assert.Equal(0, alice.VoiceBeatsSent);
        Assert.NotNull(InVoice(rooms[2], alice));
        Assert.NotNull(InVoice(rooms[1], alice));
    }

    [Fact]
    public async Task A_full_state_that_is_missing_is_asked_for()
    {
        using var alice = Node("alice");
        using var bob = Node("bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1, 20_000);
        using var voice = ra.JoinVoice();
        await TestUtil.WaitFor(() => InVoice(rb, alice) != null, 20_000);
        await TestUtil.WaitFor(() => alice.VoiceBeatsSent > 0, 20_000);

        lock (rb.IndirectGate) rb.Voice.Clear();   // as if the statement had never arrived
        await TestUtil.WaitFor(() => bob.VoiceStatesAsked > 0 && InVoice(rb, alice) != null, 20_000);
    }

    [Fact]
    public async Task Someone_who_joins_a_call_is_told_who_is_in_it_and_asks_for_what_they_lack()
    {
        using var alice = Node("alice");
        using var bob = Node("bob");
        using var carol = Node("carol");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1, 20_000);
        using var voiceA = ra.JoinVoice();
        using var voiceB = rb.JoinVoice();
        await TestUtil.WaitFor(() => InVoice(ra, bob) != null && InVoice(rb, alice) != null, 20_000);

        var rc = await carol.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => InVoice(rc, alice) != null && InVoice(rc, bob) != null, 20_000);
        Assert.True(carol.VoiceStatesAsked > 0);
    }

    [Fact]
    public async Task An_earlier_version_that_joins_a_call_is_sent_the_states_as_before()
    {
        using var alice = Node("alice");
        using var bob = Node("bob");
        using var old = Node("old", takesBeats: false);
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1, 20_000);
        using var voiceA = ra.JoinVoice();
        using var voiceB = rb.JoinVoice();
        await TestUtil.WaitFor(() => InVoice(ra, bob) != null, 20_000);

        var ro = await old.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => InVoice(ro, alice) != null && InVoice(ro, bob) != null, 20_000);
        Assert.Equal(0, old.VoiceStatesAsked);
    }

    [Fact]
    public void A_short_statement_holds_only_for_the_key_that_signed_it_and_for_its_time()
    {
        using var writer = Yaparr.Identity.PeerIdentity.Generate();
        using var other = Yaparr.Identity.PeerIdentity.Generate();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var beat = SignedVoiceBeat.Create(writer, "room", now - 1000, now, up: 3);
        var key = Convert.ToBase64String(writer.PublicKey);
        Assert.True(SignedVoiceBeat.Verify(beat, "room", key));
        Assert.False(SignedVoiceBeat.Verify(beat, "another room", key));
        Assert.False(SignedVoiceBeat.Verify(beat, "room", Convert.ToBase64String(other.PublicKey)));
        Assert.False(SignedVoiceBeat.Verify(beat with { Of = beat.Of - 1 }, "room", key));
        Assert.False(SignedVoiceBeat.Verify(SignedVoiceBeat.Create(writer, "room", now - 700_000, now - 600_000, up: null), "room", key));
    }
}
