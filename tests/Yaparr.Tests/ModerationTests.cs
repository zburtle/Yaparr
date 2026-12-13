using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Voice;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class ModerationTests
{
    private sealed record Room(ChatNode Owner, ChatNode B, ChatNode C, ChatRoom Ro, ChatRoom Rb, ChatRoom Rc, InMemoryDiscoveryHub Hub, string Invite);

    private static async Task<Room> Trio()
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
        return new Room(a, b, c, ra, rb, rc, hub, key.ToString());
    }

    private static List<string> Collect(ChatRoom room)
    {
        var texts = new List<string>();
        room.MessageReceived += m => { lock (texts) texts.Add(m.Text); };
        return texts;
    }

    private static bool Has(List<string> texts, string text) { lock (texts) return texts.Contains(text); }

    [Fact]
    public void An_order_is_only_good_when_its_signer_really_signed_it()
    {
        var admin = PeerIdentity.Generate();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var target = PeerIdentity.Generate().AccountId.Value;
        var ban = SignedMod.Create(admin, "room", SignedMod.Ban, target, "carol", now);
        Assert.True(SignedMod.Verify(ban, "room", out var signer));
        Assert.Equal(admin.AccountId, signer);
        Assert.False(SignedMod.Verify(ban, "another room", out _));
        Assert.False(SignedMod.Verify(ban with { Kind = SignedMod.Unban }, "room", out _));
        Assert.False(SignedMod.Verify(ban with { Target = PeerIdentity.Generate().AccountId.Value }, "room", out _));
        Assert.False(SignedMod.Verify(ban with { Kind = SignedMod.DeleteMessage }, "room", out _)); // a message key is 32 characters, not 64
        Assert.False(SignedMod.Verify(SignedMod.Create(admin, "room", SignedMod.Ban, target, "x", now + 3_600_000), "room", out _));
    }

    [Fact]
    public async Task A_banned_member_disappears_for_everyone_and_their_messages_stop_and_come_back_when_unbanned()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var atOwner = Collect(t.Ro); var atBob = Collect(t.Rb);

        await t.Rc.SendAsync("before the ban");
        await TestUtil.WaitFor(() => Has(atOwner, "before the ban") && Has(atBob, "before the ban"), 20_000);

        t.Ro.Ban(t.C.AccountId, "carol");
        await TestUtil.WaitFor(() => t.Rb.IsBanned(t.C.AccountId) && t.Ro.IsBanned(t.C.AccountId), 20_000);
        Assert.Equal("carol", t.Rb.Banned.Single().Name);
        // Her old messages are hidden too, and she is not a member for anyone.
        Assert.DoesNotContain(t.Rb.GetHistory(), m => m.Text == "before the ban");
        await TestUtil.WaitFor(() => t.Rb.Members.All(m => m.Account != t.C.AccountId) && t.Ro.Members.All(m => m.Account != t.C.AccountId), 20_000);

        await t.Rc.SendAsync("after the ban");
        await Task.Delay(1500);
        Assert.False(Has(atOwner, "after the ban"));
        Assert.False(Has(atBob, "after the ban"));

        t.Ro.Unban(t.C.AccountId);
        await TestUtil.WaitFor(() => !t.Rb.IsBanned(t.C.AccountId), 20_000);
        await TestUtil.WaitFor(() => t.Rb.Members.Any(m => m.Account == t.C.AccountId) && t.Ro.Members.Any(m => m.Account == t.C.AccountId), 30_000);
        await t.Rc.SendAsync("welcome back");
        await TestUtil.WaitFor(() => Has(atOwner, "welcome back") && Has(atBob, "welcome back"), 20_000);
    }

    [Fact]
    public async Task A_person_who_was_away_when_they_were_banned_is_told_when_they_come_back()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        await t.Rc.LeaveAsync();
        await TestUtil.WaitFor(() => t.Ro.Members.All(m => m.Account != t.C.AccountId) && t.Rb.Members.All(m => m.Account != t.C.AccountId), 20_000);
        t.Ro.Ban(t.C.AccountId, "carol");
        await TestUtil.WaitFor(() => t.Rb.IsBanned(t.C.AccountId), 20_000);

        var back = await t.C.JoinRoomAsync(RoomKey.Parse(t.Invite), "lobby");
        await TestUtil.WaitFor(() => back.IsBanned(t.C.AccountId), 30_000);
        Assert.All(t.Ro.Members, m => Assert.NotEqual(t.C.AccountId, m.Account));
    }

    [Fact]
    public async Task Only_the_owner_and_admins_can_ban_and_an_admin_cannot_ban_an_admin_or_the_owner()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;

        Assert.Throws<InvalidOperationException>(() => t.Rb.Ban(t.C.AccountId, "carol"));
        Assert.Throws<InvalidOperationException>(() => t.Rc.DeleteSound("0000000000000000"));

        t.Ro.SetAdmin(t.B.AccountId, true);
        await TestUtil.WaitFor(() => t.Rb.MyRole == RoomRole.Admin, 20_000);
        Assert.Throws<InvalidOperationException>(() => t.Rb.Ban(t.Owner.AccountId, "owner"));
        Assert.Throws<InvalidOperationException>(() => t.Rb.Ban(t.B.AccountId, "me"));
        Assert.Throws<InvalidOperationException>(() => t.Ro.Ban(t.B.AccountId, "bob")); // remove the admin first
        Assert.Throws<InvalidOperationException>(() => t.Ro.Ban(t.Owner.AccountId, "me"));
    }

    [Fact]
    public async Task An_order_that_arrives_before_the_news_that_its_signer_is_an_admin_counts_once_the_news_does()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var atCarol = Collect(t.Rc);
        await t.Ro.SendAsync("to be taken down");
        await TestUtil.WaitFor(() => Has(atCarol, "to be taken down"), 20_000);
        var message = t.Rc.GetHistory().Single(m => m.Text == "to be taken down");
        using var dave = PeerIdentity.Generate();

        // Bob's ban and deletion reach Carol, who has not heard that the owner made Bob an admin.
        t.C.ReceiveOrdersForTest(t.Rc, t.B.Id, t.B.OrderForTest(t.Rb, SignedMod.Ban, dave.AccountId.Value, "dave"));
        t.C.ReceiveOrdersForTest(t.Rc, t.B.Id, t.B.OrderForTest(t.Rb, SignedMod.DeleteMessage, SignedMessage.KeyOf(t.Owner.Id.Value, message.Id), ""));
        Assert.False(t.Rc.IsBanned(dave.AccountId));
        Assert.Contains(t.Rc.GetHistory(), m => m.Text == "to be taken down");

        t.Ro.SetAdmin(t.B.AccountId, true);
        await TestUtil.WaitFor(() => t.Rc.IsBanned(dave.AccountId) && t.Rc.GetHistory().All(m => m.Text != "to be taken down"), 20_000);
    }

    [Fact]
    public async Task An_order_held_from_someone_who_is_never_made_an_admin_does_nothing()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        using var dave = PeerIdentity.Generate();

        t.C.ReceiveOrdersForTest(t.Rc, t.B.Id, t.B.OrderForTest(t.Rb, SignedMod.Ban, dave.AccountId.Value, "dave"));
        t.Ro.SetAdmin(t.C.AccountId, true);   // a change of admins that is not about Bob
        await TestUtil.WaitFor(() => t.Rc.MyRole == RoomRole.Admin, 20_000);
        Assert.False(t.Rc.IsBanned(dave.AccountId));
    }

    [Fact]
    public async Task An_admins_ban_counts_and_goes_away_with_the_admin()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        t.Ro.SetAdmin(t.B.AccountId, true);
        await TestUtil.WaitFor(() => t.Rb.MyRole == RoomRole.Admin && t.Rc.RoleOf(t.B.AccountId) == RoomRole.Admin, 20_000);

        t.Rb.Ban(t.C.AccountId, "carol");
        await TestUtil.WaitFor(() => t.Ro.IsBanned(t.C.AccountId), 20_000);

        // The owner's word beats an admin's: bob cannot lift a ban the owner made.
        t.Ro.Ban(t.C.AccountId, "carol");
        await TestUtil.WaitFor(() => t.Ro.Banned.Count == 1, 5_000);
        t.Rb.Unban(t.C.AccountId);
        await Task.Delay(1000);
        Assert.True(t.Ro.IsBanned(t.C.AccountId));
        Assert.True(t.Rb.IsBanned(t.C.AccountId));

        // Where the owner has said nothing, a ban lasts only while its admin is one.
        var other = PeerIdentity.Generate().AccountId;
        t.Rb.Ban(other, "mallory");
        await TestUtil.WaitFor(() => t.Ro.IsBanned(other), 20_000);
        t.Ro.SetAdmin(t.B.AccountId, false);
        await TestUtil.WaitFor(() => !t.Ro.IsBanned(other), 20_000);
    }

    private static byte[] Picture(int w, int h)
    {
        var b = new byte[40];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(b, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16), (uint)w);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(20), (uint)h);
        return b;
    }

    [Fact]
    public async Task The_picture_of_a_deleted_message_is_deleted_too_unless_another_message_shows_the_same_file()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var shared = t.C.PrepareAttachment(Picture(20, 10), "shared.png");
        var lonely = t.C.PrepareAttachment(Picture(30, 15), "lonely.png");
        await t.Rc.SendAsync(shared.ToText("first"));
        await t.Rc.SendAsync(shared.ToText("second"));
        await t.Rc.SendAsync(lonely.ToText("only one"));
        await TestUtil.WaitFor(() => t.Ro.GetHistory().Count(m => m.Attachment != null) == 3 && t.Owner.HasAttachment(shared.Hash) && t.Owner.HasAttachment(lonely.Hash), 30_000);

        // The only message with a picture goes: so does the file. One of two messages with the same file goes: the file stays for the other.
        t.Ro.DeleteMessage(t.Ro.GetHistory().Single(m => m.Attachment?.Hash == lonely.Hash));
        t.Ro.DeleteMessage(t.Ro.GetHistory().Single(m => m.Text == "first"));
        await TestUtil.WaitFor(() => !t.Owner.HasAttachment(lonely.Hash) && t.Ro.GetHistory().All(m => m.Text != "first"), 30_000);
        Assert.True(t.Owner.HasAttachment(shared.Hash), "the other message still shows it");

        t.Ro.DeleteMessage(t.Ro.GetHistory().Single(m => m.Text == "second"));
        await TestUtil.WaitFor(() => !t.Owner.HasAttachment(shared.Hash), 30_000);
    }

    [Fact]
    public async Task A_message_an_admin_deletes_goes_for_everyone_and_does_not_come_back_with_the_history()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var atOwner = Collect(t.Ro);
        await t.Rc.SendAsync("something bad");
        await t.Rc.SendAsync("something fine");
        await TestUtil.WaitFor(() => Has(atOwner, "something bad") && Has(atOwner, "something fine"), 20_000);

        var bad = t.Ro.GetHistory().Single(m => m.Text == "something bad");
        Assert.Throws<InvalidOperationException>(() => t.Rb.DeleteMessage(bad));
        t.Ro.DeleteMessage(bad);
        await TestUtil.WaitFor(() => t.Rb.GetHistory().All(m => m.Text != "something bad") && t.Rc.GetHistory().All(m => m.Text != "something bad"), 20_000);
        Assert.Contains(t.Rb.GetHistory(), m => m.Text == "something fine");

        var d = TestUtil.NewNode(t.Hub, "dave");
        using var ____ = d;
        var rd = await d.JoinRoomAsync(RoomKey.Parse(t.Invite), "lobby");
        await TestUtil.WaitFor(() => rd.GetHistory().Any(m => m.Text == "something fine"), 30_000);
        await Task.Delay(500);
        Assert.DoesNotContain(rd.GetHistory(), m => m.Text == "something bad");
    }

    [Fact]
    public async Task An_owner_can_delete_the_message_they_just_sent_holding_only_its_key()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var atB = Collect(t.Rb);
        // The app shows what you send before it has come back as a message, so all it holds is the id, and the key made of it.
        string id = await t.Ro.SendAsync("oops, wrong room");
        string key = ChatMessage.KeyOf(t.Owner.Id, id);
        await TestUtil.WaitFor(() => Has(atB, "oops, wrong room"), 20_000);

        Assert.Throws<InvalidOperationException>(() => t.Rc.DeleteMessage(key));
        t.Ro.DeleteMessage(key);
        await TestUtil.WaitFor(() => t.Rb.GetHistory().All(m => m.Text != "oops, wrong room") && t.Rc.GetHistory().All(m => m.Text != "oops, wrong room"), 20_000);
        Assert.DoesNotContain(t.Ro.GetHistory(), m => m.Text == "oops, wrong room");
    }

    [Fact]
    public async Task A_member_who_is_no_admin_can_delete_their_own_messages_and_only_those()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var atOwner = Collect(t.Ro);
        string mine = await t.Rc.SendAsync("sent by mistake");
        await t.Rb.SendAsync("b's message");
        await TestUtil.WaitFor(() => Has(atOwner, "sent by mistake") && Has(atOwner, "b's message"), 20_000);

        // Not an admin, and still: the one they sent is theirs.
        Assert.Equal(RoomRole.Member, t.Rc.MyRole);
        var theirs = t.Rc.GetHistory().Single(m => m.Text == "b's message");
        Assert.Throws<InvalidOperationException>(() => t.Rc.DeleteMessage(theirs));
        t.Rc.DeleteMessage(ChatMessage.KeyOf(t.C.Id, mine));

        await TestUtil.WaitFor(() => t.Ro.GetHistory().All(m => m.Text != "sent by mistake") && t.Rb.GetHistory().All(m => m.Text != "sent by mistake")
            && t.Rc.GetHistory().All(m => m.Text != "sent by mistake"), 20_000);
        Assert.Contains(t.Ro.GetHistory(), m => m.Text == "b's message");

        // It stays deleted for someone who joins later.
        var d = TestUtil.NewNode(t.Hub, "dave");
        using var ____ = d;
        var rd = await d.JoinRoomAsync(RoomKey.Parse(t.Invite), "lobby");
        await TestUtil.WaitFor(() => rd.GetHistory().Any(m => m.Text == "b's message"), 30_000);
        await Task.Delay(500);
        Assert.DoesNotContain(rd.GetHistory(), m => m.Text == "sent by mistake");
    }

    [Fact]
    public async Task An_admin_can_remove_anyones_sound()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var clip = SoundClip.FromPcm(Enumerable.Range(0, 48000).Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * 440 * i / 48000))).ToArray());
        var added = t.Rc.AddSound("airhorn", clip);
        await TestUtil.WaitFor(() => t.Ro.Sounds.Any(s => s.Name == "airhorn") && t.Rb.Sounds.Any(s => s.Name == "airhorn"), 20_000);

        Assert.Throws<InvalidOperationException>(() => t.Rb.DeleteSound(added.Id));
        t.Ro.DeleteSound(added.Id);
        await TestUtil.WaitFor(() => t.Rb.Sounds.All(s => s.Name != "airhorn") && t.Rc.Sounds.All(s => s.Name != "airhorn"), 20_000);
        Assert.Null(t.Rb.GetSound(added.Id));
        // The file goes with it, on every computer that had it.
        var hash = SoundClip.HashOf(clip.Data);
        await TestUtil.WaitFor(() => !t.Owner.HasAttachment(hash) && !t.B.HasAttachment(hash) && !t.C.HasAttachment(hash), 20_000);
    }

    [Fact]
    public async Task An_admin_can_rename_anyones_sound_and_the_owner_of_it_can_rename_it_again()
    {
        var t = await Trio();
        using var _ = t.Owner; using var __ = t.B; using var ___ = t.C;
        var clip = SoundClip.FromPcm(Enumerable.Range(0, 48000).Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * 440 * i / 48000))).ToArray());
        var added = t.Rc.AddSound("airhorn", clip);
        await TestUtil.WaitFor(() => t.Ro.Sounds.Any(s => s.Name == "airhorn") && t.Rb.Sounds.Any(s => s.Name == "airhorn"), 20_000);

        // A plain member cannot rename a sound that is not theirs; the owner of the room can.
        Assert.Throws<InvalidOperationException>(() => t.Rb.RenameSound(added.Id, "mine now"));
        t.Ro.RenameSound(added.Id, "air horn");
        await TestUtil.WaitFor(() => t.Rb.Sounds.Any(s => s.Name == "air horn") && t.Rc.Sounds.Any(s => s.Name == "air horn"), 20_000);
        Assert.DoesNotContain(t.Rb.Sounds, s => s.Name == "airhorn");

        // The one who added it can name it again, and that is the newer word.
        await Task.Delay(50);
        t.Rc.RenameSound(added.Id, "honk");
        await TestUtil.WaitFor(() => t.Ro.Sounds.Any(s => s.Name == "honk") && t.Rb.Sounds.Any(s => s.Name == "honk"), 20_000);
    }

    [Fact]
    public async Task The_bans_are_remembered_across_a_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yaparr-mod-" + Guid.NewGuid().ToString("N"));
        try
        {
            var hub = new InMemoryDiscoveryHub();
            var identity = PeerIdentity.Generate();
            var key = RoomKey.Generate(identity.AccountId);
            var target = PeerIdentity.Generate().AccountId;
            ChatNodeOptions Options() => new()
            {
                Identity = identity, RolesDirectory = dir, DisplayName = "owner",
                DiscoveryFactory = mux => hub.CreateClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, mux.LocalPort)),
                DiscoveryInterval = TimeSpan.FromMilliseconds(300), Network = TestUtil.FastNetwork,
            };
            using (var first = new ChatNode(Options()))
            {
                var room = await first.JoinRoomAsync(key, "lobby");
                room.Ban(target, "mallory");
                Assert.True(room.IsBanned(target));
            }
            using var second = new ChatNode(Options());
            var again = await second.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
            Assert.True(again.IsBanned(target));
            Assert.Equal("mallory", again.Banned.Single().Name);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_room_without_an_owner_has_no_moderation()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice");
        var room = await a.JoinRoomAsync("old room");
        Assert.Throws<InvalidOperationException>(() => room.Ban(PeerIdentity.Generate().AccountId, "x"));
        Assert.Empty(room.Banned);
    }
}
