using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

public class EditEnvelopeTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void An_edit_round_trips_and_is_filed_under_the_message_it_changes()
    {
        var text = MessageEnvelope.WrapEdit(Key.ToUpperInvariant(), "new words");
        Assert.True(MessageEnvelope.IsEditText(text));
        Assert.True(MessageEnvelope.TryReadEdit(text, out var target, out var body));
        Assert.Equal(Key, target);
        Assert.Equal("new words", body);
        Assert.Equal(Key, MessageEnvelope.AnnotationTarget(text));
        Assert.Equal(Key, MessageEnvelope.Parse(text).Edit);
    }

    [Fact]
    public void Reactions_are_filed_too_and_ordinary_messages_are_not()
    {
        Assert.Equal(Key, MessageEnvelope.AnnotationTarget(MessageEnvelope.WrapReaction(Key, "👍", true)));
        Assert.Null(MessageEnvelope.AnnotationTarget("hello"));
        Assert.Null(MessageEnvelope.AnnotationTarget(MessageEnvelope.Wrap("hi", Key, null)));
        // An edit without a good target is still kept out of the messages, under "".
        Assert.Equal("", MessageEnvelope.AnnotationTarget("\u0001yaparr-env1\u0001{\"u\":{\"t\":\"nope\"}}\u0001x"));
    }

    [Fact]
    public void An_edit_is_not_something_to_find_in_a_search_of_its_own()
    {
        Assert.Equal("", SearchText.Of(MessageEnvelope.WrapEdit(Key, "new words")));
        Assert.Equal("plain", SearchText.Of("plain"));
    }

    [Fact]
    public void A_bad_key_cannot_be_edited_and_an_edit_is_not_a_reaction()
    {
        Assert.Throws<ArgumentException>(() => MessageEnvelope.WrapEdit("short", "x"));
        Assert.False(MessageEnvelope.TryReadReaction(MessageEnvelope.WrapEdit(Key, "x"), out _));
        Assert.False(MessageEnvelope.TryReadEdit(MessageEnvelope.WrapReaction(Key, "👍", true), out _, out _));
    }

    [Fact]
    public void The_latest_edit_by_the_author_wins_and_anyone_elses_does_not_count()
    {
        var author = new PeerId(new string('a', 64));
        var other = new PeerId(new string('b', 64));
        string AuthorOf(string k) => k == Key ? author.Value : null!;
        PeerId Account(string from) => new(from);
        var edits = EditTally.Build(new (string, string, long, string)[]
        {
            ("k1", author.Value, 10, MessageEnvelope.WrapEdit(Key, "first")),
            ("k3", other.Value, 99, MessageEnvelope.WrapEdit(Key, "forged")),
            ("k2", author.Value, 20, MessageEnvelope.WrapEdit(Key, "second")),
            ("k0", author.Value, 5, MessageEnvelope.WrapEdit(Key, "older, arrives late")),
            ("k4", author.Value, 30, MessageEnvelope.WrapEdit(new string('f', 32), "message not held")),
        }, Account, AuthorOf);
        Assert.Equal("second", edits[Key].Body);
        Assert.Single(edits);
    }

    [Fact]
    public void At_the_same_moment_the_key_decides_so_every_device_agrees()
    {
        var author = new PeerId(new string('a', 64));
        var a = ("ka", author.Value, 10L, MessageEnvelope.WrapEdit(Key, "from ka"));
        var b = ("kb", author.Value, 10L, MessageEnvelope.WrapEdit(Key, "from kb"));
        PeerId Account(string from) => new(from);
        Assert.Equal("from kb", EditTally.Build(new[] { a, b }, Account, _ => author.Value)[Key].Body);
        Assert.Equal("from kb", EditTally.Build(new[] { b, a }, Account, _ => author.Value)[Key].Body);
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class EditTests
{
    private sealed record Trio(ChatNode A, ChatNode B, ChatNode C, ChatRoom Ra, ChatRoom Rb, ChatRoom Rc, InMemoryDiscoveryHub Hub, string Invite);

    private static async Task<Trio> Start()
    {
        var hub = new InMemoryDiscoveryHub();
        var a = TestUtil.NewNode(hub, "alice");
        var b = TestUtil.NewNode(hub, "bob");
        var c = TestUtil.NewNode(hub, "carol");
        var key = RoomKey.Generate(a.AccountId);
        var ra = await a.JoinRoomAsync(key, "lobby");
        var rb = await b.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var rc = await c.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 2 && rb.Members.Count >= 2 && rc.Members.Count >= 2, 30_000);
        return new Trio(a, b, c, ra, rb, rc, hub, key.ToString());
    }

    private static bool Shows(ChatRoom room, string text, bool edited) => room.GetHistory().Any(m => m.Body == text && m.Edited == edited);

    [Fact]
    public async Task An_edit_replaces_the_words_for_everyone_and_marks_them_edited()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        var received = new List<string>();
        var edited = new List<string>();
        t.Rb.MessageReceived += m => { lock (received) received.Add(m.Text); };
        t.Rb.MessageEdited += k => { lock (edited) edited.Add(k); };

        string id = await t.Rc.SendAsync("helo world");
        string key = ChatMessage.KeyOf(t.C.Id, id);
        await TestUtil.WaitFor(() => Shows(t.Rb, "helo world", false), 20_000);

        await t.Rc.EditMessage(key, "hello world");
        await TestUtil.WaitFor(() => Shows(t.Ra, "hello world", true) && Shows(t.Rb, "hello world", true) && Shows(t.Rc, "hello world", true), 20_000);
        Assert.DoesNotContain(t.Ra.GetHistory(), m => m.Body == "helo world");
        // One message, not two: the edit is not shown as a message of its own, and it is announced as an edit.
        Assert.Single(t.Rb.GetHistory(), m => m.Key == key);
        Assert.DoesNotContain(t.Rb.GetHistory(), m => m.Text.Contains("yaparr-env1") && m.Key != key);
        lock (received) Assert.DoesNotContain(received, r => r.Contains("hello world"));
        await TestUtil.WaitFor(() => { lock (edited) return edited.Contains(key); }, 5_000);

        // One message by key, as edited; none for a message that is not held.
        var one = t.Rb.GetMessage(key);
        Assert.True(one is { Edited: true });
        Assert.Equal("hello world", one!.Body);
        Assert.Null(t.Rb.GetMessage(new string('d', 32)));

        // Edited again: the latest wins.
        await t.Rc.EditMessage(key, "hello, world!");
        await TestUtil.WaitFor(() => Shows(t.Ra, "hello, world!", true) && Shows(t.Rb, "hello, world!", true), 20_000);
    }

    [Fact]
    public async Task An_edit_keeps_the_reply_and_stays_on_the_same_key_so_reactions_stay_attached()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        string firstId = await t.Ra.SendAsync("question?");
        string firstKey = ChatMessage.KeyOf(t.A.Id, firstId);
        await TestUtil.WaitFor(() => Shows(t.Rc, "question?", false), 20_000);

        string id = await t.Rc.SendAsync("anser", null, firstKey);
        string key = ChatMessage.KeyOf(t.C.Id, id);
        await TestUtil.WaitFor(() => Shows(t.Ra, "anser", false), 20_000);
        await t.Ra.SendReactionAsync(key, "👍", true);
        await t.Rc.EditMessage(key, "answer");
        await TestUtil.WaitFor(() => Shows(t.Ra, "answer", true) && Shows(t.Rb, "answer", true), 20_000);

        var shown = t.Ra.GetHistory().Single(m => m.Key == key);
        Assert.Equal(firstKey, shown.Parts.ReplyTo);
        await TestUtil.WaitFor(() => t.Ra.GetReactions().For(key).Any(r => r.Emoji == "👍"), 10_000);
    }

    [Fact]
    public async Task Nobody_can_edit_someone_elses_message()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        string id = await t.Ra.SendAsync("alice says hi");
        string key = ChatMessage.KeyOf(t.A.Id, id);
        await TestUtil.WaitFor(() => Shows(t.Rb, "alice says hi", false) && Shows(t.Rc, "alice says hi", false), 20_000);

        // Politely refused here ...
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await t.Rb.EditMessage(key, "bob was here"));
        // ... and, when bob sends the edit by hand, ignored by everyone: it is not alice's.
        await t.Rb.SendAsync(MessageEnvelope.WrapEdit(key, "forged by bob"));
        await Task.Delay(1500);
        Assert.True(Shows(t.Ra, "alice says hi", false));
        Assert.True(Shows(t.Rc, "alice says hi", false));
        Assert.DoesNotContain(t.Rc.GetHistory(), m => m.Body.Contains("forged"));
        // Not even the owner of the room can put words in someone else's mouth: admins can delete, not rewrite.
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await t.Ra.EditMessage(new string('e', 32), "nothing there"));
    }

    [Fact]
    public async Task Only_plain_words_can_be_edited_and_a_deleted_message_cannot_be_brought_back_by_an_edit()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        string id = await t.Rc.SendAsync("regret");
        string key = ChatMessage.KeyOf(t.C.Id, id);
        await TestUtil.WaitFor(() => Shows(t.Ra, "regret", false), 20_000);

        await Assert.ThrowsAsync<ArgumentException>(async () => await t.Rc.EditMessage(key, "   "));
        t.Rc.DeleteMessage(key);
        await TestUtil.WaitFor(() => t.Ra.GetHistory().All(m => m.Key != key), 20_000);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await t.Rc.EditMessage(key, "back again"));
        // Even an edit that was already on its way does not show a deleted message.
        await t.Rc.SendAsync(MessageEnvelope.WrapEdit(key, "back again"));
        await Task.Delay(1000);
        Assert.DoesNotContain(t.Ra.GetHistory(), m => m.Key == key);
        Assert.DoesNotContain(t.Rb.GetHistory(), m => m.Body == "back again");
    }

    [Fact]
    public async Task Someone_who_joins_later_gets_the_edited_words()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        string id = await t.Rb.SendAsync("fisrt");
        string key = ChatMessage.KeyOf(t.B.Id, id);
        await TestUtil.WaitFor(() => Shows(t.Ra, "fisrt", false), 20_000);
        await t.Rb.EditMessage(key, "first");
        await TestUtil.WaitFor(() => Shows(t.Ra, "first", true), 20_000);

        var d = TestUtil.NewNode(t.Hub, "dave");
        using var ____ = d;
        var rd = await d.JoinRoomAsync(RoomKey.Parse(t.Invite), "lobby");
        await TestUtil.WaitFor(() => Shows(rd, "first", true), 30_000);
        Assert.DoesNotContain(rd.GetHistory(), m => m.Body == "fisrt");
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class DirectEditTests
{
    private static async Task<(ChatNode Alice, ChatNode Bob, DirectChat ToBob, DirectChat ToAlice)> Pair()
    {
        var hub = new InMemoryDiscoveryHub();
        var alice = TestUtil.NewNode(hub, "alice");
        var bob = TestUtil.NewNode(hub, "bob");
        var ra = await alice.JoinRoomAsync("lobby");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);
        return (alice, bob, await alice.OpenDirectChatAsync(bob.Id), await bob.OpenDirectChatAsync(alice.Id));
    }

    private static bool Shows(DirectChat chat, string text, bool edited) => chat.History.Any(m => m.Body == text && m.Edited == edited);

    [Fact]
    public async Task An_edit_in_a_direct_chat_shows_on_both_sides_and_is_not_a_message()
    {
        var (alice, bob, toBob, toAlice) = await Pair();
        using var _ = alice; using var __ = bob;
        var received = new List<ChatMessage>();
        var edited = new List<string>();
        toAlice.MessageReceived += m => { lock (received) received.Add(m); };
        toAlice.MessageEdited += k => { lock (edited) edited.Add(k); };

        string id = await toBob.SendAsync("helo");
        await TestUtil.WaitFor(() => Shows(toAlice, "helo", false));
        var theirKey = toAlice.History.Single().Key;
        var myKey = toBob.History.Single().Key;

        await toBob.EditMessage(myKey, "hello");
        await TestUtil.WaitFor(() => Shows(toAlice, "hello", true) && Shows(toBob, "hello", true));
        Assert.Single(toAlice.History);
        Assert.Single(toBob.History);
        lock (received) Assert.Single(received);
        await TestUtil.WaitFor(() => { lock (edited) return edited.Contains(theirKey); }, 5_000);
        Assert.Equal("hello", toAlice.GetMessage(theirKey)?.Body);
        Assert.True(toBob.GetMessage(myKey)?.Edited);
        Assert.Equal(ChatMessage.KeyOf(alice.Id, id), myKey);

        await toBob.EditMessage(myKey, "hello!");
        await TestUtil.WaitFor(() => Shows(toAlice, "hello!", true) && Shows(toBob, "hello!", true));
    }

    [Fact]
    public async Task Nobody_can_edit_what_the_other_person_wrote_in_a_direct_chat()
    {
        var (alice, bob, toBob, toAlice) = await Pair();
        using var _ = alice; using var __ = bob;
        await toBob.SendAsync("from alice");
        await TestUtil.WaitFor(() => Shows(toAlice, "from alice", false));
        var key = toAlice.History.Single().Key;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await toAlice.EditMessage(key, "bob was here"));
        // Sent by hand, it names her message but is signed as his: it does not count.
        await toAlice.SendAsync(MessageEnvelope.WrapEdit(key, "forged"));
        await Task.Delay(1500);
        Assert.True(Shows(toBob, "from alice", false));
        Assert.True(Shows(toAlice, "from alice", false));
        await Assert.ThrowsAsync<KeyNotFoundException>(async () => await toBob.EditMessage(new string('c', 32), "nothing"));
    }
}
