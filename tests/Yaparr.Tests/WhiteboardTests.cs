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

    private static JsonElement Read(string state) => JsonDocument.Parse(state).RootElement;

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
        var r = Read(s);
        Assert.Equal(3, r.GetProperty("s").GetArrayLength());
        Assert.Equal(3, r.GetProperty("u").GetArrayLength());
        Assert.Equal(1, r.GetProperty("s")[1][0].GetInt32());      // Bob is the second to have drawn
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
    public void A_stroke_has_at_most_forty_five_points_and_a_page_at_most_four_hundred_strokes()
    {
        var s = Board.Begin("", Alice)!;
        Assert.NotNull(Board.Apply(s, "sk2" + string.Concat(Enumerable.Repeat("0a0b", 45)), Alice));
        Assert.Null(Board.Apply(s, "sk2" + string.Concat(Enumerable.Repeat("0a0b", 46)), Alice));
        for (int i = 0; i < 400; i++) s = Board.Apply(s, Dot, Alice)!;
        Assert.Null(Board.Apply(s, Dot, Bob));                       // full
        Assert.Contains("full", Board.View(s, new List<string>(), Alice).Status);
    }

    [Fact]
    public void Undo_takes_back_your_own_last_stroke_and_only_the_host_can_clear()
    {
        var s = Board.Begin("", Alice)!;
        s = Board.Apply(s, Dot, Alice)!;
        s = Board.Apply(s, Line, Bob)!;
        s = Board.Apply(s, Dot, Alice)!;
        var undone = Board.Apply(s, "undo", Alice)!;
        Assert.Equal(2, Read(undone).GetProperty("s").GetArrayLength());
        Assert.Equal("r3", Read(undone).GetProperty("s")[1][1].GetString() + Read(undone).GetProperty("s")[1][2].GetInt32());   // Bob's line is still there
        Assert.Null(Board.Apply(Board.Begin("", Alice)!, "undo", Alice));          // nothing of yours to take back
        Assert.Null(Board.Apply(s, "clear", Bob));
        Assert.Equal(0, Read(Board.Apply(s, "clear", Alice)!).GetProperty("s").GetArrayLength());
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
        await TestUtil.WaitFor(() => rb.GetActivity(board)!.State.Contains("\"s\":[]"), 20_000);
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
