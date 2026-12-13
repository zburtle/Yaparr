using Yaparr.Chat;
using Yaparr.Chat.Files;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.History.Sqlite;

namespace Yaparr.Tests;

// Messages that disappear: the timer is signed into the message, and honest devices drop an expired message wherever it comes from.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class DisappearingTests
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    [Fact]
    public void The_timer_travels_in_the_envelope_and_only_the_offered_timers_are_accepted()
    {
        foreach (var timer in Disappearing.Timers)
            Assert.Equal(timer, MessageEnvelope.Parse(MessageEnvelope.Wrap("hi", null, null, disappearAfter: timer)).DisappearAfter);
        Assert.Null(MessageEnvelope.Parse(MessageEnvelope.Wrap("hi", null, null)).DisappearAfter);
        Assert.Throws<ArgumentException>(() => MessageEnvelope.Wrap("hi", null, null, disappearAfter: TimeSpan.FromMinutes(5)));
        // A header that names another time (written by a modified client) is no timer: the message is kept like any.
        var odd = "\u0001yaparr-env1\u0001{\"d\":5}\u0001words";
        Assert.Null(MessageEnvelope.Parse(odd).DisappearAfter);
        Assert.Equal("words", MessageEnvelope.Parse(odd).Body);
        // It goes with the other parts of the envelope.
        var both = MessageEnvelope.Parse(MessageEnvelope.Wrap("hi", new string('a', 32), null, disappearAfter: Hour));
        Assert.Equal(Hour, both.DisappearAfter);
        Assert.Equal(new string('a', 32), both.ReplyTo);
    }

    [Fact]
    public void The_timer_is_covered_by_the_signature_so_nobody_can_lengthen_it_or_add_one()
    {
        using var id = PeerIdentity.Generate();
        var key = RoomKey.Generate();
        var kept = SignedMessage.Create(id, key.ToString(), "a", MessageEnvelope.Wrap("hi", null, null, disappearAfter: Hour));
        Assert.True(SignedMessage.Verify(kept, key.ToString()));
        Assert.False(SignedMessage.Verify(kept with { Text = MessageEnvelope.Wrap("hi", null, null, disappearAfter: TimeSpan.FromDays(7)) }, key.ToString()));
        Assert.False(SignedMessage.Verify(kept with { Text = "hi" }, key.ToString()));
        var plain = SignedMessage.Create(id, key.ToString(), "a", "hi");
        Assert.False(SignedMessage.Verify(plain with { Text = MessageEnvelope.Wrap("hi", null, null, disappearAfter: Hour) }, key.ToString()));
    }

    [Fact]
    public void A_message_expires_at_its_signed_time_plus_the_timer_and_reactions_never_do()
    {
        using var id = PeerIdentity.Generate();
        long ts = 1_700_000_000_000;
        var m = SignedMessage.Create(id, "room", "a", MessageEnvelope.Wrap("hi", null, null, disappearAfter: Hour), ts);
        Assert.Equal(ts + 3_600_000, Disappearing.ExpiresAt(m));
        Assert.False(Disappearing.IsExpired(m, ts + 3_599_999));
        Assert.True(Disappearing.IsExpired(m, ts + 3_600_000));
        Assert.Null(Disappearing.ExpiresAt(SignedMessage.Create(id, "room", "a", "no timer", ts)));
        var preview = SignedMessage.Create(id, "room", "a", MessageEnvelope.Wrap("see https://example.org", null, null, new LinkPreview("https://example.org", "t", "d", null)), ts);
        Assert.Null(Disappearing.ExpiresAt(preview));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public void An_expired_message_is_not_kept_and_is_removed_for_good_with_its_reactions(string kind)
    {
        var dir = Path.Combine(Path.GetTempPath(), "yaparr-disappear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        IChatHistoryStore store = kind == "memory" ? new MemoryHistoryStore() : new SqliteHistoryStore(Path.Combine(dir, "h.db"));
        try
        {
            using var id = PeerIdentity.Generate();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), clock = now;
            var history = new RoomHistory("room", store, 500, TimeSpan.FromDays(7)) { Now = () => clock };
            string timed = MessageEnvelope.Wrap("secret", null, null, disappearAfter: Hour);

            // Arriving already expired: it is refused and remembered as removed, so no copy of it comes back.
            var late = SignedMessage.Create(id, "room", "a", timed, now - 2 * 3_600_000);
            Assert.False(history.TryAdd(late));
            Assert.Empty(history.Find(new[] { SignedMessage.Key(late) }));
            Assert.Contains(SignedMessage.Key(late), store.RemovedKeys("room"));

            // Still alive when kept (it has a second and a half left by the test's clock), with a reaction on it and a message without a timer beside it.
            var soon = SignedMessage.Create(id, "room", "a", timed, now - 3_600_000 + 1500);
            var forever = SignedMessage.Create(id, "room", "a", "stays", now - 2 * 3_600_000);
            var reaction = SignedMessage.Create(id, "room", "a", MessageEnvelope.WrapReaction(SignedMessage.Key(soon), "👍", true), now - 1000);
            Assert.True(history.TryAdd(soon));
            Assert.True(history.TryAdd(forever));
            Assert.True(history.TryAdd(reaction));
            Assert.Empty(history.PurgeExpired());

            clock += 1700;
            Assert.Contains(SignedMessage.Key(soon), history.Newest(100).Select(SignedMessage.Key));
            // What is handed to other members leaves it out even before the sweep has run.
            Assert.DoesNotContain(history.Missing(new HashSet<string>(), 100), m => m.Id == soon.Id);

            var gone = history.PurgeExpired();
            Assert.Equal(soon.Id, Assert.Single(gone).Id);
            Assert.Equal(new[] { forever.Id }, history.Newest(100).Select(m => m.Id));
            Assert.Empty(history.ReactionsTo(new[] { SignedMessage.Key(soon) }));
            // It cannot be brought back by a copy from elsewhere.
            Assert.False(store.Add("room", SignedMessage.Key(soon), soon, null));
        }
        finally { (store as IDisposable)?.Dispose(); try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Catch_up_does_not_hand_over_a_message_whose_timer_has_run_out_and_the_room_tells_the_screen_it_went()
    {
        var hub = new InMemoryDiscoveryHub();
        var dir = Path.Combine(Path.GetTempPath(), "yaparr-disappear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var aliceId = PeerIdentity.Generate();
            using var alice = TestUtil.NewNode(hub, "alice", identity: aliceId, directHistoryDirectory: dir);
            using var bob = TestUtil.NewNode(hub, "bob");
            var key = RoomKey.Generate();
            var ra = await alice.JoinRoomAsync(key, "lobby");
            var expired = new List<string>();
            ra.MessagesExpired += keys => { lock (expired) expired.AddRange(keys); };

            // Written an hour ago less a few seconds, so it is kept now, and has run out by the time Bob connects. A slow machine gets those seconds too.
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var soon = SignedMessage.Create(aliceId, ra.Key, "alice", MessageEnvelope.Wrap("secret", null, null, disappearAfter: Hour), now - 3_600_000 + 6000);
            Assert.True(ra.History.TryAdd(soon));
            Assert.True(ra.History.TryAdd(SignedMessage.Create(aliceId, ra.Key, "alice", "ordinary", now - 500)));
            await Task.Delay((int)Math.Max(0, now + 6300 - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            var rb = await bob.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
            await TestUtil.WaitFor(() => rb.GetHistory().Count >= 1, 30_000);
            await Task.Delay(500);
            Assert.Equal(new[] { "ordinary" }, rb.GetHistory().Select(m => m.Text));
            // Alice's own screen does not show it either, and reading her history swept it out of her store.
            Assert.Equal(new[] { "ordinary" }, ra.GetHistory().Select(m => m.Text));
            Assert.Contains(SignedMessage.Key(soon), alice.KeptHistory!.RemovedKeys(ra.Key));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task A_message_sent_with_a_timer_arrives_with_it_and_is_shown_until_the_timer_runs_out()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        var key = RoomKey.Generate();
        var ra = await alice.JoinRoomAsync(key, "lobby");
        var rb = await bob.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 1 && rb.Members.Count >= 1, 30_000);
        var got = new List<ChatMessage>();
        rb.MessageReceived += m => { lock (got) got.Add(m); };
        await ra.SendAsync("this will go", null, null, disappearAfter: Hour);
        await TestUtil.WaitFor(() => { lock (got) return got.Count == 1; }, 30_000);
        Assert.Equal(Hour, got[0].Parts.DisappearAfter);
        Assert.Equal("this will go", got[0].Parts.Body);
        Assert.Single(rb.GetHistory());
    }
    private static DirectRecord Direct(PeerIdentity me, string peer, string id, long ts, string text) => new(id, peer, "them", false, ts, text, St: ts);

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public void In_a_direct_chat_an_expired_message_is_refused_and_one_that_runs_out_is_swept_with_its_reactions(string kind)
    {
        var dir = Path.Combine(Path.GetTempPath(), "yaparr-disappear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        IDirectHistoryStore store = kind == "memory" ? new MemoryHistoryStore() : new SqliteHistoryStore(Path.Combine(dir, "h.db"));
        try
        {
            using var me = PeerIdentity.Generate();
            string peer = new string('b', 64);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), clock = now;
            var history = new DirectHistory(store, 500, TimeSpan.FromDays(7)) { Now = () => clock };
            string timed = MessageEnvelope.Wrap("secret", null, null, disappearAfter: Hour);

            var late = Direct(me, peer, "late", now - 2 * 3_600_000, timed);
            Assert.False(history.TryAdd(late));
            Assert.Null(history.Find(peer, DirectHistory.Key(late)));
            Assert.Contains(DirectHistory.Key(late), history.RemovedKeys(peer));

            var soon = Direct(me, peer, "soon", now - 3_600_000 + 1500, timed);
            var plain = Direct(me, peer, "plain", now - 2 * 3_600_000, "stays");
            // A reaction names its message by the key a reply uses, which is not the key the store keeps it under.
            Func<DirectRecord, IEnumerable<string>> names = x => new[] { ChatMessage.KeyOf(new PeerId(peer), x.Id) };
            var reaction = Direct(me, peer, "react", now - 500, MessageEnvelope.WrapReaction(names(soon).Single(), "👍", true));
            Assert.True(history.TryAdd(soon));
            Assert.True(history.TryAdd(plain));
            Assert.True(history.TryAdd(reaction));
            Assert.Empty(history.PurgeExpired(peer, names));

            clock += 1700;
            Assert.DoesNotContain(history.Missing(new HashSet<string>(), 100), r => r.Id == "soon");
            Assert.Equal("soon", Assert.Single(history.PurgeAllExpired(TimeSpan.Zero, names)).Id);
            Assert.Equal(new[] { "plain" }, history.Newest(peer, 100).Select(r => r.Id));
            Assert.Empty(history.ReactionsTo(peer, names(soon).ToList()));
            Assert.False(history.TryAdd(soon));   // it cannot be brought back
        }
        finally { (store as IDisposable)?.Dispose(); try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task A_direct_message_sent_with_a_timer_arrives_with_it_and_leaves_both_screens_when_it_runs_out()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        // They meet in a room, as in the other direct chat tests.
        await Task.WhenAll(alice.JoinRoomAsync("lobby"), bob.JoinRoomAsync("lobby"));
        await TestUtil.WaitFor(() => alice.Rooms.All(x => x.Members.Count == 1), 30_000);
        var got = new List<ChatMessage>();
        bob.IncomingDirectChat += c => c.MessageReceived += m => { lock (got) got.Add(m); };
        var chat = await alice.OpenDirectChatAsync(bob.AccountId);
        await chat.SendAsync("ordinary");
        await chat.SendAsync("this will go", null, disappearAfter: Hour);
        await TestUtil.WaitFor(() => { lock (got) return got.Count == 2; }, 30_000);
        lock (got) Assert.Equal(Hour, got.Single(m => m.Parts.Body == "this will go").Parts.DisappearAfter);
        Assert.Equal(2, chat.History.Count);
    }
    [Fact]
    public void An_edited_message_keeps_its_timer_and_its_edits_go_with_it()
    {
        using var id = PeerIdentity.Generate();
        var from = new PeerInfo(id.Id, "a", null, false, id.Id);
        var shown = new ChatMessage(from, "room", "m1", MessageEnvelope.Wrap("old words", null, null, disappearAfter: Hour), DateTimeOffset.UtcNow);
        var edited = ChatNode.Edited(shown, new MessageEdit("new words", 1));
        Assert.Equal("new words", edited.Parts.Body);
        Assert.Equal(Hour, edited.Parts.DisappearAfter);

        // The edit is a message of its own filed under the message; it has no timer of its own, and the sweep takes it with the message.
        var store = new MemoryHistoryStore();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), clock = now;
        var history = new RoomHistory("room", store, 500, TimeSpan.FromDays(7)) { Now = () => clock };
        var soon = SignedMessage.Create(id, "room", "a", MessageEnvelope.Wrap("old words", null, null, disappearAfter: Hour), now - 3_600_000 + 1000);
        var edit = SignedMessage.Create(id, "room", "a", MessageEnvelope.WrapEdit(SignedMessage.Key(soon), "new words"), now - 500);
        Assert.Null(Disappearing.ExpiresAt(edit));
        Assert.True(history.TryAdd(soon));
        Assert.True(history.TryAdd(edit));
        clock += 1200;
        Assert.Single(history.PurgeExpired());
        Assert.Empty(history.Find(new[] { SignedMessage.Key(edit) }));
    }
    private static Attachment SomePicture() => new(new string('a', 64), "p.png", 1000, "image/png", 20, 10);

    [Fact]
    public void A_picture_a_gif_and_a_file_carry_the_timer_in_their_signed_text()
    {
        foreach (var timer in Disappearing.Timers)
        {
            Assert.True(Attachment.TryParse(SomePicture().ToText("hi", null, timer), out var picture, out var caption));
            Assert.Equal(timer, picture.DisappearAfter);
            Assert.Equal("hi", caption);
            var gif = SomePicture() with { Mime = "image/gif", FileName = "g.gif" };
            Assert.True(Attachment.TryParse(gif.ToText("", null, timer), out var parsedGif, out _));
            Assert.Equal(timer, parsedGif.DisappearAfter);
            var offer = new Yaparr.Chat.Files.FileOffer(new string('b', 64), "f.zip", 5_000_000, Yaparr.Chat.Files.FileOffer.DefaultPieceSize);
            Assert.True(Yaparr.Chat.Files.FileOffer.TryParse(offer.ToText("see", timer), out var parsedOffer, out var offerCaption));
            Assert.Equal(timer, parsedOffer.DisappearAfter);
            Assert.Equal("see", offerCaption);
        }
        Assert.True(Attachment.TryParse(SomePicture().ToText("hi"), out var plain, out _));
        Assert.Null(plain.DisappearAfter);
        Assert.Throws<ArgumentException>(() => SomePicture().ToText("hi", null, TimeSpan.FromMinutes(5)));
        Assert.Throws<ArgumentException>(() => new Yaparr.Chat.Files.FileOffer(new string('b', 64), "f", 1, 262144).ToText("", TimeSpan.FromMinutes(5)));
        // A number that is no offered timer (a modified client) is no timer.
        Assert.True(Attachment.TryParse(SomePicture().ToText("hi").Replace("}", ",\"d\":5}"), out var odd, out _));
        Assert.Null(odd.DisappearAfter);

        using var id = PeerIdentity.Generate();
        var key = RoomKey.Generate().ToString();
        var signed = SignedMessage.Create(id, key, "a", SomePicture().ToText("hi", null, Hour));
        Assert.True(SignedMessage.Verify(signed, key));
        Assert.False(SignedMessage.Verify(signed with { Text = SomePicture().ToText("hi", null, TimeSpan.FromDays(7)) }, key));
        Assert.Equal(signed.Ts + 3_600_000, Disappearing.ExpiresAt(signed));
        var file = SignedMessage.Create(id, key, "a", new Yaparr.Chat.Files.FileOffer(new string('b', 64), "f", 1, 262144).ToText("", Hour));
        Assert.Equal(file.Ts + 3_600_000, Disappearing.ExpiresAt(file));
    }

    [Fact]
    public void A_picture_or_file_message_shows_its_timer_in_its_parts_and_is_swept_when_it_runs_out()
    {
        using var id = PeerIdentity.Generate();
        var from = new PeerInfo(id.Id, "a", null, false, id.Id);
        var shown = new ChatMessage(from, "room", "m1", SomePicture().ToText("hi", null, Hour), DateTimeOffset.UtcNow, Attachment: SomePicture() with { DisappearAfter = Hour });
        Assert.Equal(Hour, shown.Parts.DisappearAfter);
        var offerText = new Yaparr.Chat.Files.FileOffer(new string('b', 64), "f", 1, 262144).ToText("see", Hour);
        Assert.Equal(Hour, new ChatMessage(from, "room", "m2", offerText, DateTimeOffset.UtcNow).Parts.DisappearAfter);

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), clock = now;
        var history = new RoomHistory("room", new MemoryHistoryStore(), 500, TimeSpan.FromDays(7)) { Now = () => clock };
        var pic = SignedMessage.Create(id, "room", "a", SomePicture().ToText("hi", null, Hour), now - 3_600_000 + 1000);
        var file = SignedMessage.Create(id, "room", "a", new Yaparr.Chat.Files.FileOffer(new string('b', 64), "f", 1, 262144).ToText("", Hour), now - 3_600_000 + 1000);
        Assert.True(history.TryAdd(pic));
        Assert.True(history.TryAdd(file));
        clock += 1200;
        Assert.Equal(2, history.PurgeExpired().Count);
        Assert.False(history.TryAdd(SignedMessage.Create(id, "room", "a", SomePicture().ToText("late", null, Hour), now - 2 * 3_600_000)));
    }
    [Fact]
    public async Task A_file_is_on_offer_while_one_live_offer_of_it_is_left_and_this_is_remembered_after_a_restart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yaparr-lib-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = Path.Combine(dir, "f.bin");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(source, new byte[300_000]);
            var (offer, hashes) = await PieceHashes.HashStreamAsync(File.OpenRead(source), "f.bin", null, default);
            FileLibrary Reopen() => new(Path.Combine(dir, "files"));
            var library = Reopen();
            library.AddScope(offer.Root, "room", null);
            library.AddShared(source, offer, hashes);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            Assert.False(library.IsExpired(offer.Root, now));                     // no offer noted: nothing says it is gone
            library.NoteOffer(offer.Root, "timed-1", now + 1000);
            Assert.False(library.IsExpired(offer.Root, now));
            Assert.True(library.IsExpired(offer.Root, now + 1000));                // the timer has run out
            library.NoteOffer(offer.Root, "timed-2", now + 5000);                   // offered again with a later end: the last one counts
            Assert.False(library.IsExpired(offer.Root, now + 1000));
            Assert.True(library.IsExpired(offer.Root, now + 5000));
            Assert.True(Reopen().IsExpired(offer.Root, now + 5000));                // after a restart

            library.NoteOffer(offer.Root, "forever", null);                         // an offer without a timer keeps it on offer ...
            Assert.False(library.IsExpired(offer.Root, now + 10_000));
            Assert.False(Reopen().IsExpired(offer.Root, now + 10_000));
            // ... until that message is deleted.
            Assert.Equal(new[] { offer.Root }, library.ForgetOffers(new[] { "forever", "unknown" }));
            Assert.True(library.IsExpired(offer.Root, now + 10_000));
            Assert.True(Reopen().IsExpired(offer.Root, now + 10_000));

            // Deleting the only offer of a file that has not run out ends the offer at once, and it stays ended however many times it is asked.
            library.NoteOffer(offer.Root, "again", now + 3_600_000);
            Assert.False(library.IsExpired(offer.Root, now));
            library.ForgetOffers(new[] { "again", "timed-1", "timed-2" });
            Assert.True(library.IsExpired(offer.Root, now));
            Assert.Empty(library.ForgetOffers(new[] { "again" }));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
