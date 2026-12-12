using Yaparr.AppCore;
using Yaparr.Discovery;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Tests;

public class DirectCallTests
{
    [Fact]
    public void An_invitation_to_a_call_says_so_and_is_still_a_group_chat_invitation()
    {
        var key = RoomKey.Generate();
        var ring = new RoomInvite(key.ToString(), DirectCalls.RoomName("Ana"), Group: true, Call: true);
        Assert.True(RoomInvite.TryParse(ring.ToText(), out var read));
        Assert.True(read.Call);
        Assert.True(read.Group);
        Assert.Equal("Call with Ana", read.Name);
        Assert.Equal(key.RoomId, read.RoomId);

        // An invitation that is not a call stays one that is not, and a call from a version that sent only the call mark is a group chat too.
        Assert.True(RoomInvite.TryParse(new RoomInvite(key.ToString(), "x", Group: true).ToText(), out var group));
        Assert.False(group.Call);
        Assert.True(group.Group);
    }

    [Fact]
    public void A_call_ends_with_a_decline_or_a_cancel_that_names_the_room_and_nothing_else_passes_for_one()
    {
        var room = RoomKey.Generate().RoomId;
        foreach (var kind in new[] { CallMessageKind.Decline, CallMessageKind.Cancel, CallMessageKind.Answer })
        {
            Assert.True(CallMessage.TryParse(new CallMessage(kind, room).ToText(), out var read));
            Assert.Equal(kind, read.Kind);
            Assert.Equal(room, read.RoomId);
        }
        Assert.False(CallMessage.TryParse("call me", out _));
        Assert.False(CallMessage.TryParse(null, out _));
        Assert.False(CallMessage.TryParse("\u0001yaparr-call1\u0001{\"t\":\"maybe\",\"r\":\"x\"}", out _));
        Assert.False(CallMessage.TryParse("\u0001yaparr-call1\u0001{\"t\":\"no\"}", out _));
        Assert.False(CallMessage.TryParse("\u0001yaparr-call1\u0001not json", out _));
    }

    [Fact]
    public void A_message_is_a_ring_or_the_end_of_one_only_in_a_direct_chat()
    {
        using var id = PeerIdentity.Generate();
        var me = new PeerInfo(id.Id, "ana", null);
        var ring = new RoomInvite(RoomKey.Generate().ToString(), "Call with ana", Group: true, Call: true).ToText();
        var end = new CallMessage(CallMessageKind.Cancel, "r").ToText();

        var direct = new ChatMessage(me, null, "1", ring, DateTimeOffset.UtcNow);
        Assert.NotNull(direct.Ring);
        Assert.Null(new ChatMessage(me, null, "2", end, DateTimeOffset.UtcNow).Ring);
        Assert.NotNull(new ChatMessage(me, null, "3", end, DateTimeOffset.UtcNow).CallEnd);

        // The same words in a room are only words.
        Assert.Null(new ChatMessage(me, "room", "4", ring, DateTimeOffset.UtcNow).Ring);
        Assert.Null(new ChatMessage(me, "room", "5", end, DateTimeOffset.UtcNow).CallEnd);
    }

    [Fact]
    public void A_call_rings_while_it_is_fresh_and_is_missed_after()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(DirectCalls.IsRinging(now, now));
        Assert.True(DirectCalls.IsRinging(now - TimeSpan.FromSeconds(30), now));
        Assert.False(DirectCalls.IsRinging(now - DirectCalls.RingFor - TimeSpan.FromSeconds(1), now));
        Assert.True(DirectCalls.IsRinging(now + TimeSpan.FromSeconds(30), now));   // a clock a little ahead
        Assert.False(DirectCalls.IsRinging(now + TimeSpan.FromHours(1), now));      // not a call that rings for ever
        Assert.Contains("Missed call", DirectCalls.Line(mine: false, "Ana", missed: true));
        Assert.Contains("No answer", DirectCalls.Line(mine: true, "", missed: true));
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class DirectCallNodeTests
{
    // The parts a call is made of, between two nodes: the ring is a message in the direct chat, answering joins the room it names and its voice, and the decline comes back as a message.
    [Fact]
    public async Task A_call_rings_in_the_direct_chat_and_both_end_up_in_the_voice_of_the_room_it_names()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        alice.Start();
        bob.Start();

        var aliceChat = await alice.OpenDirectChatAsync(bob.AccountId);
        var bobChat = await bob.OpenDirectChatAsync(alice.AccountId);
        var rings = new System.Collections.Concurrent.ConcurrentQueue<ChatMessage>();
        var ends = new System.Collections.Concurrent.ConcurrentQueue<ChatMessage>();
        bobChat.MessageReceived += m => { if (m.Ring != null) rings.Enqueue(m); };
        aliceChat.MessageReceived += m => { if (m.CallEnd != null) ends.Enqueue(m); };

        // Alice makes the room and joins its voice, then rings.
        var key = RoomKey.Generate(alice.AccountId);
        var aliceRoom = await alice.JoinRoomAsync(key, DirectCalls.RoomName("bob"));
        using var aliceVoice = aliceRoom.JoinVoice();
        await aliceChat.SendAsync(new RoomInvite(key.ToString(), DirectCalls.RoomName("bob"), Group: true, Call: true).ToText());

        await TestUtil.WaitFor(() => !rings.IsEmpty, 30_000);
        Assert.True(rings.TryPeek(out var ring));
        Assert.True(DirectCalls.IsRinging(ring!.Timestamp, DateTimeOffset.UtcNow));
        Assert.Equal(key.RoomId, ring.Ring!.RoomId);

        // Bob answers: joins the room and its voice, and the two hear of each other.
        var bobRoom = await bob.JoinRoomAsync(RoomKey.Parse(ring.Ring.Key), ring.Ring.Name);
        using var bobVoice = bobRoom.JoinVoice();
        await TestUtil.WaitFor(() => aliceRoom.VoiceParticipants.Count(p => !p.IsSelf) == 1 && bobRoom.VoiceParticipants.Count(p => !p.IsSelf) == 1, 30_000);

        // Hanging up is leaving the voice and then the room.
        bobVoice.Leave();
        await TestUtil.WaitFor(() => !aliceRoom.VoiceParticipants.Any(p => !p.IsSelf), 30_000);
        await bobRoom.LeaveAsync();

        // And the other way a call ends: a decline comes back as a message that names the call.
        await bobChat.SendAsync(new CallMessage(CallMessageKind.Decline, key.RoomId).ToText());
        await TestUtil.WaitFor(() => !ends.IsEmpty, 30_000);
        Assert.True(ends.TryPeek(out var end));
        Assert.Equal(CallMessageKind.Decline, end!.CallEnd!.Kind);
        Assert.Equal(key.RoomId, end.CallEnd.RoomId);
    }
}
