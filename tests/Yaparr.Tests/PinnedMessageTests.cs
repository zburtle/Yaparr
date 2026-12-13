using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class PinnedMessageTests
{
    private record Trio(ChatNode Owner, ChatNode B, ChatNode C, ChatRoom Ro, ChatRoom Rb, ChatRoom Rc, InMemoryDiscoveryHub Hub);

    private static async Task<Trio> NewTrio()
    {
        var hub = new InMemoryDiscoveryHub();
        var a = TestUtil.NewNode(hub, "owner");
        var b = TestUtil.NewNode(hub, "bob");
        var c = TestUtil.NewNode(hub, "carol");
        var key = RoomKey.Generate(a.AccountId);
        var ra = await a.JoinRoomAsync(key, "lobby");
        var rb = await b.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var rc = await c.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 2 && rb.Members.Count >= 2 && rc.Members.Count >= 2, 30_000);
        return new Trio(a, b, c, ra, rb, rc, hub);
    }

    // Sends a message and waits until the room has it, returning it as that room sees it.
    private static async Task<ChatMessage> SendAndGet(ChatRoom from, ChatRoom at, string text)
    {
        var id = await from.SendAsync(text);
        await TestUtil.WaitFor(() => at.GetHistory().Any(m => m.Id == id), 20_000);
        return at.GetHistory().Single(m => m.Id == id);
    }

    // ---- the statement ---------------------------------------------------------------------------

    private static StoredPin Entry(PeerIdentity who, string roomKey, long? at = null) =>
        SignedPin.Create(who, roomKey, RoomChannels.DefaultText, new string('a', 32), new string('b', 64), "carol", "bob", "meet at nine", 1000,
            at ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    [Fact]
    public void A_pin_is_only_good_when_it_is_well_formed_and_signed_by_its_sender()
    {
        var who = PeerIdentity.Generate();
        var pin = Entry(who, "room");
        Assert.True(SignedPin.Verify(pin, "room"));
        Assert.False(SignedPin.Verify(pin, "another room"));
        Assert.False(SignedPin.Verify(pin with { Text = "meet at ten" }, "room"));
        Assert.False(SignedPin.Verify(pin with { Chan = "0000000000000009" }, "room"));
        Assert.False(SignedPin.Verify(pin with { Chan = RoomChannels.StartMarker }, "room"));
        Assert.False(SignedPin.Verify(pin with { Text = new string('x', PinLimits.MaxText + 1) }, "room"));
        Assert.False(SignedPin.Verify(Entry(who, "room", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds()), "room"));
        // Someone else's signature over the same words does not make it theirs, and the id cannot be borrowed.
        var other = PeerIdentity.Generate();
        Assert.False(SignedPin.Verify(pin with { From = other.Id.Value, Pub = Convert.ToBase64String(other.PublicKey) }, "room"));
        Assert.NotEqual(pin.Id, Entry(other, "room", pin.At).Id);
    }

    [Fact]
    public void A_removal_is_the_same_pin_later_and_cannot_be_made_by_someone_else()
    {
        var who = PeerIdentity.Generate();
        var pin = Entry(who, "room", DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds());
        var removal = SignedPin.CreateRemoval(who, "room", pin, pin.Ts + 10);
        Assert.True(removal.Deleted);
        Assert.Equal(pin.Id, removal.Id);
        Assert.True(SignedPin.Verify(removal, "room"));
        // Another member signing a removal with the same id: the id is made from the pinner, so it does not hold.
        var other = PeerIdentity.Generate();
        var forged = SignedPin.CreateRemoval(other, "room", pin, pin.Ts + 10);
        Assert.False(SignedPin.Verify(forged, "room"));
    }

    [Fact]
    public void A_long_text_is_cut_without_splitting_an_emoji()
    {
        var who = PeerIdentity.Generate();
        var text = new string('a', PinLimits.MaxText - 1) + "😀";   // the pair straddles the limit
        var pin = SignedPin.Create(who, "room", RoomChannels.DefaultText, new string('a', 32), new string('b', 64), "carol", "bob", text, 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert.True(pin.Text.Length <= PinLimits.MaxText);
        Assert.False(char.IsHighSurrogate(pin.Text[^1]));
        Assert.True(SignedPin.Verify(pin, "room"));
    }

    // ---- between members -------------------------------------------------------------------------

    [Fact]
    public async Task Any_member_can_pin_and_everyone_sees_it_with_the_words_and_newcomers_get_the_list()
    {
        var t = await NewTrio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var message = await SendAndGet(t.Ro, t.Rb, "the party is at nine");

        var pin = t.Rb.PinMessage(message);   // bob is not an admin
        Assert.Equal("the party is at nine", pin.Text);
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 1 && t.Rc.PinnedMessages.Count == 1, 20_000);
        var seen = t.Rc.PinnedMessages.Single();
        Assert.Equal(pin.Id, seen.Id);
        Assert.Equal("the party is at nine", seen.Text);
        Assert.Equal("owner", seen.AuthorName);
        Assert.Equal("bob", seen.PinnedByName);
        Assert.Equal(message.From.Id, seen.Author);
        Assert.Equal(RoomChannels.DefaultText, seen.Channel);
        Assert.Single(t.Rc.GetPinnedMessages(RoomChannels.DefaultText));
        Assert.Empty(t.Rc.GetPinnedMessages("0000000000000099"));

        // Pinning it again changes nothing, whoever does it.
        Assert.Equal(pin.Id, t.Rb.PinMessage(message).Id);
        Assert.Single(t.Rb.PinnedMessages);

        using var d = TestUtil.NewNode(t.Hub, "dave");
        var rd = await d.JoinRoomAsync(RoomKey.Parse(t.Ro.Invite), "lobby");
        await TestUtil.WaitFor(() => rd.PinnedMessages.Count == 1, 30_000);
        Assert.Equal("the party is at nine", rd.PinnedMessages.Single().Text);
    }

    [Fact]
    public async Task The_pinner_can_unpin_and_the_owner_can_take_any_pin_down_but_other_members_cannot()
    {
        var t = await NewTrio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var one = await SendAndGet(t.Rc, t.Rb, "one");
        var two = await SendAndGet(t.Rc, t.Rb, "two");
        await TestUtil.WaitFor(() => t.Ro.GetHistory().Count(m => m.Text is "one" or "two") == 2, 20_000);

        var bobs = t.Rb.PinMessage(one);
        await TestUtil.WaitFor(() => t.Rc.PinnedMessages.Count == 1 && t.Ro.PinnedMessages.Count == 1, 20_000);
        // Carol (a member, not the pinner) cannot take bob's pin down; the pinner can.
        Assert.Throws<InvalidOperationException>(() => t.Rc.UnpinMessage(bobs.Id));
        t.Rb.UnpinMessage(bobs.Id);
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 0 && t.Rc.PinnedMessages.Count == 0 && t.Rb.PinnedMessages.Count == 0, 20_000);
        Assert.Throws<KeyNotFoundException>(() => t.Rb.UnpinMessage(bobs.Id));

        // It can be pinned again afterwards (a new pin).
        var again = t.Rc.PinMessage(one);
        Assert.NotEqual(bobs.Id, again.Id);
        t.Rc.PinMessage(two);
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 2 && t.Rb.PinnedMessages.Count == 2, 20_000);
        Assert.Equal(new[] { "two", "one" }, t.Rb.PinnedMessages.Select(p => p.Text));   // newest pin first

        // The owner takes down carol's pin of "one", which no member but carol could.
        Assert.Throws<InvalidOperationException>(() => t.Rb.UnpinMessage(again.Id));
        t.Ro.UnpinMessage(again.Id);
        await TestUtil.WaitFor(() => t.Rb.PinnedMessages.Count == 1 && t.Rc.PinnedMessages.Count == 1, 20_000);
        Assert.Equal("two", t.Rc.PinnedMessages.Single().Text);
    }

    [Fact]
    public async Task A_pin_can_be_taken_down_from_another_device_of_the_pinners_account_but_not_by_another_account()
    {
        var hub = new InMemoryDiscoveryHub();
        var owner = TestUtil.NewNode(hub, "owner");
        var key = RoomKey.Generate(owner.AccountId);
        var ro = await owner.JoinRoomAsync(key, "lobby");
        // Two devices of bob's account.
        var account = PeerIdentity.Generate();
        var phone = TestUtil.NewNode(hub, "bob phone", identity: account.CreateDevice());
        var laptop = TestUtil.NewNode(hub, "bob laptop", identity: account.CreateDevice());
        var carol = TestUtil.NewNode(hub, "carol");
        using var _ = owner; using var __ = phone; using var ___ = laptop; using var ____ = carol;
        var rp = await phone.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var rl = await laptop.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var rc = await carol.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ro.Members.Count >= 3 && rp.Members.Count >= 3 && rl.Members.Count >= 3 && rc.Members.Count >= 3, 30_000);
        var message = await SendAndGet(ro, rp, "pin me");

        var pin = rp.PinMessage(message);
        await TestUtil.WaitFor(() => rl.PinnedMessages.Count == 1 && rc.PinnedMessages.Count == 1 && ro.PinnedMessages.Count == 1, 20_000);
        Assert.Throws<InvalidOperationException>(() => rc.UnpinMessage(pin.Id));   // another account
        rl.UnpinMessage(pin.Id);                                                    // the pinner's other device
        await TestUtil.WaitFor(() => ro.PinnedMessages.Count == 0 && rc.PinnedMessages.Count == 0 && rp.PinnedMessages.Count == 0 && rl.PinnedMessages.Count == 0, 20_000);
    }

    [Fact]
    public async Task A_pin_shows_the_edited_words_of_its_message()
    {
        var t = await NewTrio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var message = await SendAndGet(t.Rc, t.Rb, "meet at nine");
        t.Rb.PinMessage(message);
        await TestUtil.WaitFor(() => t.Rc.PinnedMessages.Count == 1 && t.Ro.PinnedMessages.Count == 1, 20_000);
        Assert.False(t.Ro.PinnedMessages.Single().Edited);

        await t.Rc.EditMessage(message.Key, "meet at ten");
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Single().Text == "meet at ten" && t.Rb.PinnedMessages.Single().Text == "meet at ten", 20_000);
        Assert.True(t.Ro.PinnedMessages.Single().Edited);
    }

    [Fact]
    public async Task A_banned_persons_message_is_not_shown_in_the_pins_until_they_are_unbanned()
    {
        var t = await NewTrio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var byCarol = await SendAndGet(t.Rc, t.Rb, "carol's");
        t.Rb.PinMessage(byCarol);   // pinned by someone else, who stays
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 1 && t.Rc.PinnedMessages.Count == 1, 20_000);

        t.Ro.Ban(t.C.AccountId, "carol");
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 0 && t.Rb.PinnedMessages.Count == 0, 20_000);

        t.Ro.Unban(t.C.AccountId);
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 1 && t.Rb.PinnedMessages.Count == 1, 20_000);

        // Blocking them hides it for the one who blocks, and for nobody else.
        t.Owner.Block(t.C.AccountId);
        Assert.Empty(t.Ro.PinnedMessages);
        Assert.Single(t.Rb.PinnedMessages);
    }

    [Fact]
    public async Task A_pin_goes_when_its_message_is_deleted_by_its_author_or_by_an_admin()
    {
        var t = await NewTrio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var byCarol = await SendAndGet(t.Rc, t.Rb, "carol's");
        var byBob = await SendAndGet(t.Rb, t.Rb, "bob's");
        t.Rb.PinMessage(byCarol);
        t.Rb.PinMessage(byBob);
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 2 && t.Rc.PinnedMessages.Count == 2, 20_000);

        t.Rc.DeleteMessage(byCarol.Key);   // the author of the message, who did not pin it
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 1 && t.Rb.PinnedMessages.Count == 1 && t.Rc.PinnedMessages.Count == 1, 20_000);
        Assert.Equal("bob's", t.Ro.PinnedMessages.Single().Text);

        t.Ro.DeleteMessage(byBob.Key);     // an admin
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 0 && t.Rb.PinnedMessages.Count == 0 && t.Rc.PinnedMessages.Count == 0, 20_000);
    }

    [Fact]
    public async Task The_delete_order_of_a_pinned_message_is_kept_when_old_orders_are_forgotten()
    {
        var hub = new InMemoryDiscoveryHub();
        var identity = PeerIdentity.Generate();
        using var a = TestUtil.NewNode(hub, "owner", identity: identity);
        var room = await a.JoinRoomAsync(RoomKey.Generate(identity.AccountId), "lobby");
        var pinnedKey = new string('a', 32);
        var otherKey = new string('c', 32);
        long old = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds();
        var pin = SignedPin.Create(identity, room.Key, RoomChannels.DefaultText, pinnedKey, new string('b', 64), "x", "owner", "words", 1, old);
        lock (room.PinGate) room.PinEntries[pin.Id] = pin;
        lock (room.ModGate)
            foreach (var key in new[] { pinnedKey, otherKey })
            {
                var order = SignedMod.Create(identity, room.Key, SignedMod.DeleteMessage, key, "", old);
                room.ModEntries[SignedMod.SlotOf(order, identity.Id)] = order;
            }

        typeof(ChatNode).GetMethod("PruneMods", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(a, new object[] { room });

        lock (room.ModGate)
        {
            Assert.Contains(room.ModEntries.Values, m => m.Target == pinnedKey);   // the pin outlives the message, so its order stays
            Assert.DoesNotContain(room.ModEntries.Values, m => m.Target == otherKey);
        }
        Assert.Empty(room.PinnedMessages);   // and the pin stays hidden
    }

    [Fact]
    public async Task An_admin_can_take_a_pin_down_until_they_lose_the_role()
    {
        var t = await NewTrio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        t.Ro.SetAdmin(t.B.AccountId, true);
        await TestUtil.WaitFor(() => t.Rb.Admins.Count == 1 && t.Rc.Admins.Count == 1, 20_000);
        var message = await SendAndGet(t.Ro, t.Rc, "hello");
        var pin = t.Rc.PinMessage(message);
        await TestUtil.WaitFor(() => t.Rb.PinnedMessages.Count == 1, 20_000);

        t.Rb.UnpinMessage(pin.Id);
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 0 && t.Rc.PinnedMessages.Count == 0, 20_000);

        // The order lapses with the role, and the pin is back: it is the admin's word that took it down.
        t.Ro.SetAdmin(t.B.AccountId, false);
        await TestUtil.WaitFor(() => t.Ro.PinnedMessages.Count == 1 && t.Rc.PinnedMessages.Count == 1, 20_000);
    }

    [Fact]
    public async Task A_pin_keeps_its_words_when_the_message_is_not_held_and_a_channel_holds_a_limited_number()
    {
        var t = await NewTrio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var message = await SendAndGet(t.Rb, t.Rb, "keep me");
        t.Rb.PinMessage(message);
        await TestUtil.WaitFor(() => t.Rc.PinnedMessages.Count == 1, 20_000);
        // A pin of a message that has aged out of this device's history (here: one it never held) still shows its own copy of the words.
        var stranger = PeerIdentity.Generate();
        var gone = SignedPin.Create(stranger, t.Rc.Key, RoomChannels.DefaultText, new string('d', 32), new string('e', 64), "old friend", "stranger", "long ago", 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 60_000);
        lock (t.Rc.PinGate) t.Rc.PinEntries[gone.Id] = gone;
        Assert.Contains(t.Rc.PinnedMessages, p => p.Text == "long ago" && !p.Edited);
        Assert.Contains(t.Rc.PinnedMessages, p => p.Text == "keep me");

        // Fill the channel up to the limit with pins from a stranger, as they would arrive, and see that no more are taken.
        var who = PeerIdentity.Generate();
        long at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 100_000;
        lock (t.Rb.PinGate)
            for (int i = 1; i < PinLimits.PerChannel; i++)
            {
                var e = SignedPin.Create(who, t.Rb.Key, RoomChannels.DefaultText, i.ToString("x32"), new string('b', 64), "x", "y", "t" + i, 1, at + i);
                t.Rb.PinEntries[e.Id] = e;
            }
        Assert.Equal(PinLimits.PerChannel, t.Rb.PinnedMessages.Count);
        var another = await SendAndGet(t.Rb, t.Rb, "one too many");
        var ex = Assert.Throws<InvalidOperationException>(() => t.Rb.PinMessage(another));
        Assert.Contains("50", ex.Message);
    }

    [Fact]
    public async Task Pins_are_still_there_after_a_restart()
    {
        var folder = Path.Combine(Path.GetTempPath(), "yaparr-pins-" + Guid.NewGuid().ToString("N"));
        try
        {
            var identity = PeerIdentity.Generate();
            var key = RoomKey.Generate(identity.AccountId);
            using (var first = TestUtil.NewNode(new InMemoryDiscoveryHub(), "alice", identity: identity, soundboardDirectory: Path.Combine(folder, "lists")))
            {
                var room = await first.JoinRoomAsync(key, "lobby");
                var id = await room.SendAsync("remember this");
                await TestUtil.WaitFor(() => room.GetHistory().Any(m => m.Id == id), 20_000);
                room.PinMessage(room.GetHistory().Single(m => m.Id == id));
            }
            using var second = TestUtil.NewNode(new InMemoryDiscoveryHub(), "alice", identity: identity, soundboardDirectory: Path.Combine(folder, "lists"));
            var again = await second.JoinRoomAsync(key, "lobby");
            Assert.Equal("remember this", Assert.Single(again.PinnedMessages).Text);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}
