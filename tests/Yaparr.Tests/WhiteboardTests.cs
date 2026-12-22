using System.Text.Json;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Plugins;

namespace Yaparr.Tests;

// The whiteboard plugin: a shared activity, where everyone draws at once and every stroke counts.
public class WhiteboardTests
{
    private const string Alice = "alice";
    private const string Bob = "bob";
    private static readonly ScriptActivityPlugin Board = ScriptActivityPlugin.Whiteboard();
    private static readonly string Dot = "sk2" + "0a0b";                     // one point
    private static readonly string Line = "sr3" + "0a0b" + "1c1d" + "2e2f";  // three points

    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static IReadOnlyList<ActivityItem> Items(string state, string viewer = Alice) => Board.View(state, new List<string>(), viewer).Canvas!.Items;

    [Fact]
    public void The_plugin_is_shared_and_keeps_no_score()
    {
        Assert.Equal("whiteboard", Board.Id);
        Assert.True(Board.Shared);
        Assert.False(Board.KeepsScore);
        Assert.Null(Board.Outcome(Board.Begin("", Alice)!));
        Assert.False(ScriptActivityPlugin.Chess().Shared);
        Assert.True(ScriptActivityPlugin.Chess().KeepsScore);
        Assert.Null(Board.Begin("something", Alice));
    }

    [Fact]
    public void Anyone_can_draw_and_strokes_are_kept_in_order_with_who_drew_them()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(s, Dot, Alice)!;
        s = Board.Apply(s, Line, Bob)!;
        s = Board.Apply(s, Dot, "carol")!;
        var items = Items(s);
        Assert.Equal(3, items.Count);
        Assert.Equal("#d62828", Assert.IsType<ActivityStroke>(items[1]).Color);        // Bob's, between the other two
        Assert.Equal("", Board.View(s, new List<string>(), Alice).Status);   // no counts
    }

    [Theory]
    [InlineData("sk2")]                       // no points
    [InlineData("sx20a0b")]                   // no such colour
    [InlineData("sk50a0b")]                   // no such width
    [InlineData("sk20a0")]                    // half a point
    [InlineData("sk2zzzz")]                   // off the page
    [InlineData("sk20a0bUPPR")]               // not base 36 lower case
    [InlineData("draw")]
    [InlineData("")]
    public void A_stroke_that_is_not_good_is_refused(string move) => Assert.Null(Board.Apply(Board.Begin("", Alice)!, move, Alice));

    [Fact]
    public void A_stroke_has_at_most_forty_five_points_and_a_page_at_most_five_thousand_items()
    {
        var s = Board.Begin("", Alice)!;
        Assert.NotNull(Board.Apply(s, "sk2" + string.Concat(Enumerable.Repeat("0a0b", 45)), Alice));
        Assert.Null(Board.Apply(s, "sk2" + string.Concat(Enumerable.Repeat("0a0b", 46)), Alice));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var heavy = "sr3" + string.Concat(Enumerable.Repeat("0a0b1c1d", 22)) + "0a0b";   // the longest stroke there is: 45 points
        for (int i = 0; i < 5000; i++) s = Board.Apply(s, heavy, i % 2 == 0 ? Alice : Bob)!;
        var added = watch.Elapsed;
        Assert.Null(Board.Apply(s, Dot, Bob));                       // full
        watch.Restart();
        var view = Board.View(s, new List<string>(), Alice);
        var drawn = watch.Elapsed;
        Assert.Equal(5000, view.Canvas!.Items.Count);
        Assert.Contains("full", view.Status);
        Assert.True(added < TimeSpan.FromSeconds(60) && drawn < TimeSpan.FromSeconds(5), $"adding took {added}, drawing {drawn}");
        Assert.NotNull(Board.Apply(Board.Apply(s, "clear", Alice)!, Dot, Bob));    // clearing makes room
    }

    [Fact]
    public void Undo_takes_back_your_own_last_stroke_and_only_the_host_can_clear()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(s, Dot, Alice)!;
        s = Board.Apply(s, Line, Bob)!;
        s = Board.Apply(s, Dot, Alice)!;
        var undone = Board.Apply(s, "undo", Alice)!;
        Assert.Equal(2, Items(undone).Count);
        Assert.Equal("#d62828", Assert.IsType<ActivityStroke>(Items(undone)[1]).Color);   // Bob's line is still there
        Assert.Null(Board.Apply(Board.Begin("", Alice)!, "undo", Alice));          // nothing of yours to take back
        Assert.Null(Board.Apply(s, "clear", Bob));
        Assert.Empty(Items(Board.Apply(s, "clear", Alice)!));
        Assert.Null(Board.Apply(Board.Begin("", Alice)!, "clear", Alice));         // nothing to clear
    }

    [Fact]
    public void The_view_has_a_canvas_with_the_strokes_and_the_pen_you_chose()
    {
        var s = Board.Apply(Board.Begin("", Alice)!, Line, Alice)!;
        var view = Board.View(s, new List<string> { "c:b", "w:4" }, Bob);
        var canvas = view.Canvas!;
        Assert.Equal((1000, 750), (canvas.Width, canvas.Height));
        Assert.Equal("#1d4ed8", canvas.InkColor);
        Assert.Equal(16, canvas.InkWidth);
        var stroke = Assert.Single(canvas.Strokes);
        Assert.Equal("#d62828", stroke.Color);
        Assert.Equal(new double[] { 10, 11, 48, 49, 86, 87 }, stroke.Points.Select(v => Math.Round(v)).ToArray());
        Assert.Contains(view.Buttons, b => b.Id == "!undo");
        Assert.DoesNotContain(view.Buttons, b => b.Id == "!clear");               // only the one who started it
        Assert.Contains(Board.View(s, new List<string>(), Alice).Buttons, b => b.Id == "!clear");
        Assert.Contains(view.Buttons, b => b.Text == "Blue" && b.Active && b.Color == "#1d4ed8");
        Assert.DoesNotContain(view.Buttons, b => b.Text == "Red" && b.Active);
    }

    [Fact]
    public void Taps_choose_the_pen_and_a_stroke_becomes_a_move_in_that_pen()
    {
        var s = Board.Begin("", Alice)!;
        var sel = Board.Tap(s, new List<string>(), "!c:g", Alice).Selection.ToList();
        sel = Board.Tap(s, sel, "!w", Alice).Selection.ToList();           // 2 -> 3
        var stroke = Board.Tap(s, sel, "stroke:0a0b1c1d", Alice);
        Assert.Equal("sg30a0b1c1d", stroke.Move);
        Assert.Equal(sel, stroke.Selection);                                // the pen stays chosen
        Assert.Null(Board.Tap(s, sel, "stroke:zzzzzzzz", Alice).Move);
        Assert.Null(Board.Tap(s, sel, "!undo", Alice).Move);                // nothing to undo yet
        Assert.Equal("sk20a0b", Board.Tap(s, new List<string>(), "stroke:0a0b", Alice).Move);   // black and thin to begin with
        var widths = new List<string>();
        for (int i = 0; i < 4; i++) { sel = Board.Tap(s, sel, "!w", Alice).Selection.ToList(); widths.Add(sel[1]); }
        Assert.Equal(new[] { "w:4", "w:1", "w:2", "w:3" }, widths);
    }
}

public class WhiteboardItemsTests
{
    private const string Alice = "alice", Bob = "bob";
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly ScriptActivityPlugin Board = ScriptActivityPlugin.Whiteboard();

    private static IReadOnlyList<ActivityItem> Items(string state) => Board.View(state, new List<string>(), Alice).Canvas!.Items;

    [Fact]
    public void Words_can_be_put_on_the_page_where_a_person_taps()
    {
        var s = Board.Begin("", Alice)!;
        var tap = Board.Tap(s, new List<string> { "c:r", "w:3" }, "text:500:100:Hello, world", Bob);
        Assert.Equal("tr3dw2sHello, world", tap.Move);                 // red, size 3, x 500, y 100 (base 36: 'dw' and '2s')
        s = Board.Apply(s, tap.Move!, Bob)!;
        var text = Assert.IsType<ActivityText>(Assert.Single(Items(s)));
        Assert.Equal(("#d62828", 70.0, 500.0, 100.0, "Hello, world"), (text.Color, text.Size, text.X, text.Y, text.Text));
        Assert.Equal("", Board.View(s, new List<string>(), Alice).Status);
    }

    [Fact]
    public void Words_and_pictures_can_be_moved_by_anyone_and_the_move_can_be_undone()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(s, "sk20a0b", Alice)!;                                   // line 0: a stroke
        s = Board.Apply(s, "tk2dw2sHello", Alice)!;                              // line 1: words at 500, 100
        s = Board.Apply(s, $"i0a0a1e:100:{Hash}", Alice)!;                       // line 2: a picture
        var text = Assert.IsType<ActivityText>(Items(s).OfType<ActivityText>().Single());
        var picture = Assert.IsType<ActivityPicture>(Items(s).OfType<ActivityPicture>().Single());
        Assert.Equal((1, 2), (text.Ref, picture.Ref));
        var tap = Board.Tap(s, new List<string> { "m:1" }, "move:1:20:30", Bob);
        Assert.Equal("m001" + "0k" + "0u", tap.Move);                            // line 1 ('001'), x 20 ('0k'), y 30 ('0u')
        s = Board.Apply(s, tap.Move!, Bob)!;
        Assert.Equal((20.0, 30.0), (Items(s).OfType<ActivityText>().Single().X, Items(s).OfType<ActivityText>().Single().Y));
        s = Board.Apply(s, "m0020b0c", Alice)!;   // the picture (line 2) to 11, 12
        Assert.Equal((11.0, 12.0), (Items(s).OfType<ActivityPicture>().Single().X, Items(s).OfType<ActivityPicture>().Single().Y));
        s = Board.Apply(s, "undo", Alice)!;                                       // takes back the picture's move
        Assert.Equal(10.0, Items(s).OfType<ActivityPicture>().Single().X);
        s = Board.Apply(s, "undo", Bob)!;                                         // and Bob's move of the words
        Assert.Equal(500.0, Items(s).OfType<ActivityText>().Single().X);
    }

    [Fact]
    public void Only_words_and_pictures_that_are_there_can_be_moved_and_move_mode_is_kept_on_this_device()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(s, "sk20a0b", Alice)!;
        Assert.Null(Board.Apply(s, "m0000a0b", Alice));                           // line 0 is a stroke
        Assert.Null(Board.Apply(s, "m0050a0b", Alice));                           // no line 5
        Assert.Null(Board.Tap(s, new List<string>(), "move:0:1:1", Alice).Move);
        var on = Board.Tap(s, new List<string>(), "!move", Alice);
        Assert.Contains("m:1", on.Selection);
        Assert.True(Board.View(s, on.Selection, Alice).Canvas!.Moving);
        Assert.False(Board.View(s, Board.Tap(s, on.Selection, "!move", Alice).Selection, Alice).Canvas!.Moving);
    }

    [Theory]
    [InlineData("text:5000:10:hi")]                    // off the page, the tap is clamped, so this one is fine
    public void Words_tapped_off_the_page_are_pulled_back_onto_it(string cell) => Assert.NotNull(Board.Tap(Board.Begin("", Alice)!, new List<string>(), cell, Alice).Move);

    [Theory]
    [InlineData("text:10:10:   ")]                    // nothing but spaces
    [InlineData("text:10:10:")]
    public void Empty_words_are_not_put_on_the_page(string cell) => Assert.Null(Board.Tap(Board.Begin("", Alice)!, new List<string>(), cell, Alice).Move);

    [Fact]
    public void Long_words_and_control_characters_are_refused()
    {
        var s = Board.Begin("", Alice)!;
        Assert.Null(Board.Tap(s, new List<string>(), "text:10:10:" + new string('x', 121), Alice).Move);
        Assert.Null(Board.Apply(s, "tk20a0b" + new string('x', 121), Alice));
        Assert.Null(Board.Apply(s, "tk20a0b   ", Alice));
        Assert.NotNull(Board.Apply(s, "tk20a0b" + new string('x', 120), Alice));
    }

    [Fact]
    public void The_eraser_writes_in_black()
    {
        var tap = Board.Tap(Board.Begin("", Alice)!, new List<string> { "c:w" }, "text:10:10:x", Alice);
        Assert.StartsWith("tk", tap.Move);
    }

    [Fact]
    public void A_picture_is_put_on_the_page_by_its_hash_and_size()
    {
        var s = Board.Begin("", Alice)!;
        var tap = Board.Tap(s, new List<string>(), $"image:100:200:400:12345:{Hash}", Alice);
        Assert.NotNull(tap.Move);
        s = Board.Apply(s, tap.Move!, Alice)!;
        var picture = Assert.IsType<ActivityPicture>(Assert.Single(Items(s)));
        Assert.Equal((Hash, 12345L, 100.0, 200.0, 400.0), (picture.Hash, picture.Bytes, picture.X, picture.Y, picture.Width));
        Assert.Equal("", Board.View(s, new List<string>(), Alice).Status);
    }

    [Theory]
    [InlineData("image:10:10:400:0:" + Hash)]                                  // no bytes
    [InlineData("image:10:10:400:9999999:" + Hash)]                            // over 8 MB
    [InlineData("image:10:10:5:100:" + Hash)]                                  // too narrow
    [InlineData("image:10:10:400:100:ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("image:10:10:400:100:abc")]
    public void A_picture_that_cannot_be_used_is_refused(string cell) => Assert.Null(Board.Tap(Board.Begin("", Alice)!, new List<string>(), cell, Alice).Move);

    [Fact]
    public void A_page_holds_thirty_pictures()
    {
        var s = Board.Begin("", Alice)!;
        for (int i = 0; i < 30; i++) s = Board.Apply(s, "i0a0a1e:100:" + Hash, Alice)!;
        Assert.Null(Board.Apply(s, "i0a0a1e:100:" + Hash, Bob));
        Assert.NotNull(Board.Apply(Board.Apply(s, "clear", Alice)!, "i0a0a1e:100:" + Hash, Bob));
    }

    [Fact]
    public void Undo_takes_back_the_latest_item_of_any_kind_even_when_others_added_after_it()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(s, "sk20a0b", Alice)!;                  // 1  Alice
        s = Board.Apply(s, "tk20a0bone", Alice)!;               // 2  Alice
        s = Board.Apply(s, "sr20a0b", Bob)!;                    // 3  Bob
        s = Board.Apply(s, "undo", Alice)!;                     // takes back 2, though Bob drew after it
        var items = Items(s);
        Assert.Equal(2, items.Count);
        Assert.IsType<ActivityStroke>(items[0]);
        Assert.Equal("#d62828", Assert.IsType<ActivityStroke>(items[1]).Color);
        s = Board.Apply(s, "undo", Alice)!;                     // now the first
        Assert.Equal("#d62828", Assert.IsType<ActivityStroke>(Assert.Single(Items(s))).Color);
        Assert.Null(Board.Apply(s, "undo", Alice));             // nothing left of Alice's
        s = Board.Apply(s, "undo", Bob)!;
        Assert.Empty(Items(s));
    }

    [Fact]
    public void Undoing_the_last_item_leaves_nothing_behind_and_does_not_use_up_room()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(Board.Apply(s, "sk20a0b", Alice)!, "undo", Alice)!;
        Assert.Empty(Items(s));
        Assert.Contains("\"n\":0", s);
    }

    [Fact]
    public void An_undo_that_has_to_be_noted_keeps_the_order_of_the_rest()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(s, "tk2" + "0a0a" + "first", Alice)!;
        s = Board.Apply(s, "sg20a0b", Bob)!;
        s = Board.Apply(s, "tk2" + "0b0b" + "second", Alice)!;
        s = Board.Apply(s, "sr20c0d", Bob)!;
        s = Board.Apply(s, "undo", Alice)!;                     // cancels "second", which is not the last line
        s = Board.Apply(s, "undo", Bob)!;                       // cancels Bob's last, which is the last line
        var items = Items(s);
        Assert.Equal(2, items.Count);
        Assert.Equal("first", Assert.IsType<ActivityText>(items[0]).Text);
        Assert.Equal("#16a34a", Assert.IsType<ActivityStroke>(items[1]).Color);
    }
}

public class SharedTallyTests
{
    private static readonly ScriptActivityPlugin Board = ScriptActivityPlugin.Whiteboard();
    private static readonly string Game = new('a', 32);

    private static (string Key, string Actor, long Ts, ActivityMove Move) Stroke(string key, string actor, long ts, string move) =>
        (key.PadRight(32, '0'), actor, ts, new ActivityMove(Game, Game, move));

    [Fact]
    public void Every_stroke_counts_in_the_order_of_its_time_whatever_order_they_arrive_in()
    {
        var a = Stroke("1", "alice", 100, "sk20a0b");
        var b = Stroke("2", "bob", 100, "sr20c0d");      // the same time: the key breaks the tie
        var c = Stroke("3", "alice", 50, "sg20e0f");
        var one = new ActivityTally().BuildShared(Board, Game, "", "alice", new[] { a, b, c })!;
        var two = new ActivityTally().BuildShared(Board, Game, "", "alice", new[] { c, b, a })!;
        Assert.Equal(3, one.Steps.Count);
        Assert.Equal(one.State, two.State);
        Assert.Equal(new[] { c.Key, a.Key, b.Key }, one.Steps.Select(x => x.Key));
    }

    [Fact]
    public void A_stroke_that_arrives_late_but_is_older_is_put_where_it_belongs_and_the_rest_is_kept_otherwise()
    {
        var tally = new ActivityTally();
        var a = Stroke("1", "alice", 100, "sk20a0b");
        var b = Stroke("2", "bob", 200, "sr20c0d");
        var first = tally.BuildShared(Board, Game, "", "alice", new[] { a, b })!;
        var d = Stroke("4", "bob", 300, "sb20g0h");
        Assert.Equal(3, tally.BuildShared(Board, Game, "", "alice", new[] { a, b, d })!.Steps.Count);   // appended
        var early = Stroke("5", "alice", 10, "sg20e0f");
        var all = tally.BuildShared(Board, Game, "", "alice", new[] { a, b, d, early })!;
        Assert.Equal(early.Key, all.Steps[0].Key);
        Assert.Equal(4, all.Steps.Count);
        Assert.NotEqual(first.State, all.State);
    }

    [Fact]
    public void A_move_the_plugin_refuses_or_for_another_activity_is_left_out()
    {
        var good = Stroke("1", "alice", 100, "sk20a0b");
        var bad = Stroke("2", "bob", 200, "clear");                      // only the one who started it may clear
        var other = (Key: "3".PadRight(32, '0'), Actor: "bob", Ts: 300L, Move: new ActivityMove(new string('b', 32), new string('b', 32), "sk20a0b"));
        var game = new ActivityTally().BuildShared(Board, Game, "", "alice", new[] { good, bad, other })!;
        Assert.Single(game.Steps);
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class WhiteboardRoomTests
{

    [Fact]
    public async Task Two_people_draw_at_once_in_a_room_and_every_stroke_counts_everywhere()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice");
        using var b = TestUtil.NewNode(hub, "bob");
        BuiltInPlugins.Register(a);
        BuiltInPlugins.Register(b);
        var key = RoomKey.Generate(a.AccountId);
        var ra = await a.JoinRoomAsync(key, "lobby");
        var rb = await b.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 1 && rb.Members.Count >= 1, 30_000);

        var board = await ra.StartActivityAsync("whiteboard");
        await TestUtil.WaitFor(() => rb.GetActivity(board) != null, 20_000);
        // Both draw without waiting for each other: with a chain of moves one of them would be dropped.
        var drawn = new[]
        {
            ra.MoveAsync(board, "sk20a0b"), rb.MoveAsync(board, "sr30c0d"),
            ra.MoveAsync(board, "sg20e0f"), rb.MoveAsync(board, "sb20g0h"),
        };
        await Task.WhenAll(drawn);
        try { await TestUtil.WaitFor(() => ra.GetActivity(board)!.Steps.Count == 4 && rb.GetActivity(board)!.Steps.Count == 4, 30_000); }
        catch (TimeoutException) { throw new Exception($"a sees {ra.GetActivity(board)!.Steps.Count}, b sees {rb.GetActivity(board)!.Steps.Count}"); }
        Assert.Equal(ra.GetActivity(board)!.State, rb.GetActivity(board)!.State);

        await rb.MoveAsync(board, "undo");
        await TestUtil.WaitFor(() => ra.GetActivity(board)!.Steps.Count == 5, 20_000);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await rb.MoveAsync(board, "clear"));
        await ra.MoveAsync(board, "clear");
        await TestUtil.WaitFor(() => rb.GetActivity(board)!.State.Contains("\"n\":0"), 20_000);
    }

    // The smallest file ImageSniffer takes for a picture: a PNG signature and header for a 2 by 2 image (nothing decodes it; the test only moves it around).
    private static byte[] FakePng(byte tag)
    {
        var d = new byte[40];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 2, 0, 0, 0, 2 }.CopyTo(d, 0);
        d[39] = tag;
        return d;
    }

    [Fact]
    public async Task A_picture_on_a_whiteboard_is_fetched_from_the_other_people_in_the_room_and_not_shown_in_the_chat()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice");
        using var b = TestUtil.NewNode(hub, "bob");
        BuiltInPlugins.Register(a);
        BuiltInPlugins.Register(b);
        var key = RoomKey.Generate(a.AccountId);
        var ra = await a.JoinRoomAsync(key, "lobby");
        var rb = await b.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 1 && rb.Members.Count >= 1, 30_000);
        var board = await ra.StartActivityAsync("whiteboard");
        await TestUtil.WaitFor(() => rb.GetActivity(board) != null, 20_000);
        var shownBefore = ra.GetHistory().Count;

        var bytes = FakePng(7);
        var picture = a.PrepareAttachment(bytes, "cat.png");
        await ra.MoveAsync(board, $"i0a0a1e:{picture.Size}:{picture.Hash}");
        await TestUtil.WaitFor(() => rb.GetActivity(board)!.Steps.Count == 1, 20_000);
        Assert.Equal(shownBefore, ra.GetHistory().Count);                 // no message of its own for the picture
        Assert.False(b.HasAttachment(picture.Hash));
        Assert.Equal(AttachmentState.Ready, await b.FetchActivityPictureAsync(picture.Hash, picture.Size, rb, null, force: true).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(bytes, b.ReadAttachment(picture.Hash));
        // Somebody who is not there to give it cannot be fetched from, and a file with the wrong hash is never kept.
        Assert.Equal(AttachmentState.Unavailable, await b.FetchActivityPictureAsync(new string('a', 64), 100, rb, null, force: true).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(AttachmentState.Unavailable, await b.FetchActivityPictureAsync("nothex", 100, rb, null).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task There_is_one_whiteboard_to_a_channel_and_opening_it_again_goes_to_the_one_there()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice");
        BuiltInPlugins.Register(a);
        var room = await a.JoinRoomAsync(RoomKey.Generate(a.AccountId), "lobby");
        Assert.Null(room.FindActivity("whiteboard"));
        var (first, isNew) = await room.OpenActivityAsync("whiteboard");
        Assert.True(isNew);
        var (again, isNewAgain) = await room.OpenActivityAsync("whiteboard");
        Assert.False(isNewAgain);
        Assert.Equal(first, again);
        Assert.Equal(new ActivityRef(first, false), room.FindActivity("whiteboard"));
        Assert.Single(room.GetHistory(), m => m.Parts.Activity != null);
    }

    [Fact]
    public async Task A_game_that_is_over_is_replaced_by_a_new_one_but_one_that_is_going_is_not()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice");
        using var b = TestUtil.NewNode(hub, "bob");
        BuiltInPlugins.Register(a);
        BuiltInPlugins.Register(b);
        a.Start(); b.Start();
        await Task.Delay(100);
        var incoming = new TaskCompletionSource<DirectChat>();
        b.IncomingDirectChat += c => incoming.TrySetResult(c);
        var toBob = await a.OpenDirectChatAsync(b.Id).WaitAsync(TimeSpan.FromSeconds(10));
        var (first, _) = await toBob.OpenActivityAsync("chess");
        Assert.Equal((first, false), await toBob.OpenActivityAsync("chess"));
        await toBob.MoveAsync(first, "resign");
        Assert.True(toBob.FindActivity("chess")!.Over);
        var (second, isNew) = await toBob.OpenActivityAsync("chess");
        Assert.True(isNew);
        Assert.NotEqual(first, second);
        Assert.Equal(new ActivityRef(second, false), toBob.FindActivity("chess"));
        Assert.Null(toBob.FindActivity("whiteboard"));
    }

    [Fact]
    public async Task A_whiteboard_in_a_direct_chat_is_drawn_on_by_both()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice");
        using var b = TestUtil.NewNode(hub, "bob");
        BuiltInPlugins.Register(a);
        BuiltInPlugins.Register(b);
        a.Start(); b.Start();
        await Task.Delay(100);
        var incoming = new TaskCompletionSource<DirectChat>();
        b.IncomingDirectChat += c => incoming.TrySetResult(c);
        var toBob = await a.OpenDirectChatAsync(b.Id).WaitAsync(TimeSpan.FromSeconds(10));
        var key = await toBob.StartActivityAsync("whiteboard");
        var toAlice = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => toAlice.History.Any(m => m.Parts.Activity != null), 20_000);
        var bobKey = toAlice.History.Single(m => m.Parts.Activity != null).Key;
        await TestUtil.WaitFor(() => toAlice.GetActivity(bobKey) != null, 20_000);
        await toBob.MoveAsync(key, "sk20a0b");
        await toAlice.MoveAsync(bobKey, "sr30c0d");
        await TestUtil.WaitFor(() => toBob.GetActivity(key)!.Steps.Count == 2 && toAlice.GetActivity(bobKey)!.Steps.Count == 2, 30_000);
        Assert.Equal(toBob.GetActivity(key)!.State, toAlice.GetActivity(bobKey)!.State);
        Assert.Equal(0, toBob.GetRecord("whiteboard")!.Total);
    }
}
