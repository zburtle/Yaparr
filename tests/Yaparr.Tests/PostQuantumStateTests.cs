using System.Text.Json;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Post-quantum signatures on voice state (docs/post-quantum-signatures.md, stage 3).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class PostQuantumStateTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly PeerIdentity _writer = PeerIdentity.Generate();

    public void Dispose() => _writer.Dispose();

    private ChatNode Writer() => TestUtil.NewNode(_hub, "writer", identity: PeerIdentity.Import(_writer.Export()));

    private static Task Together(ChatRoom a, ChatRoom b) => TestUtil.WaitFor(() => a.Members.Count > 0 && b.Members.Count > 0, 20_000);

    private static Task Verified(ChatNode at) => TestUtil.WaitFor(() => at.ConnectedPeers.Any(p => p.PostQuantumIdentity == PostQuantumIdentity.Verified), 20_000);

    private static bool Remembered(ChatNode at, ChatNode who) => at.AccountEntries.Any(e => e.Key == "pqv:" + who.AccountId.Value && !e.Deleted);

    private static VoiceParticipant? InVoice(ChatRoom room, ChatNode who) => room.VoiceParticipants.FirstOrDefault(p => p.Peer.Id == who.Id);

    // A message sent after something has arrived, so it has too.
    private static async Task Settled(ChatRoom from, ChatRoom to)
    {
        var got = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        to.MessageReceived += m => { if (m.Text == "after") got.TrySetResult(); };
        await from.SendAsync("after");
        await got.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Once_signed_state_has_been_seen_unsigned_state_is_refused()
    {
        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        using var writer = Writer();
        var rw = await writer.JoinRoomAsync("lobby");
        await Together(rw, rb);
        await Verified(bob);

        using var voice = rw.JoinVoice();
        await TestUtil.WaitFor(() => InVoice(rb, writer) != null, 20_000);
        // The state was signed with the key bob remembers.
        await TestUtil.WaitFor(() => Remembered(bob, writer), 20_000);

        writer.SignMessages = false;   // stands in for an earlier version
        voice.Muted = true;
        await Settled(rw, rb);

        Assert.False(InVoice(rb, writer)?.Muted ?? false);
    }

    [Fact]
    public async Task Signed_states_are_still_checked_once_the_key_no_longer_goes_with_each()
    {
        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        using var writer = Writer();
        var rw = await writer.JoinRoomAsync("lobby");
        await Together(rw, rb);
        await Verified(bob);

        using var voice = rw.JoinVoice();
        await TestUtil.WaitFor(() => Remembered(bob, writer), 20_000);
        // From here on a state comes without the key, and an unsigned one would be refused.
        foreach (bool muted in new[] { true, false, true })
        {
            voice.Muted = muted;
            await TestUtil.WaitFor(() => InVoice(rb, writer)?.Muted == muted, 20_000);
        }
    }

    [Fact]
    public async Task State_from_someone_never_seen_signing_it_is_taken_unsigned()
    {
        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        using var writer = Writer();
        writer.SignMessages = false;   // a version that proves a key and does not sign these
        var rw = await writer.JoinRoomAsync("lobby");
        await Together(rw, rb);
        await Verified(bob);

        using var voice = rw.JoinVoice();
        await TestUtil.WaitFor(() => InVoice(rb, writer) != null, 20_000);
        voice.Muted = true;
        await TestUtil.WaitFor(() => InVoice(rb, writer)?.Muted == true, 20_000);
        Assert.False(Remembered(bob, writer));
    }

    [Fact]
    public void An_unsigned_record_is_written_as_earlier_versions_write_it()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var voice = SignedVoice.Create(_writer, "room", "a", 1, true, false, false);
        Assert.DoesNotContain("\"pq\"", JsonSerializer.Serialize(voice, web));
    }
}
