using System.Text.Json;
using System.Text.Json.Nodes;
using Yaparr.Chat;
using Yaparr.Plugins;

namespace Yaparr.Tests;

// The Scrabble plugin: the bag, the racks, the scoring of a play, the end of a game, and what a tap on the screen comes to.
public class ScrabbleTests
{
    private const string Alice = "alice";
    private const string Bob = "bob";
    private static readonly ScriptActivityPlugin Scrabble = ScriptActivityPlugin.Scrabble();

    private static string Start(string init = "") => Scrabble.Begin(init, Alice)!;

    // A state with some parts changed, so that a play can be tried with known tiles.
    private static string With(string state, Action<JsonObject> change)
    {
        var o = JsonNode.Parse(state)!.AsObject();
        change(o);
        return o.ToJsonString();
    }

    private static string Rack(string state, string first, string second = "AAAAAAA") =>
        With(state, o => { o["r"] = new JsonArray(first, second); });

    private static string Board(string state, params (int Row, int Col, char Letter)[] tiles) =>
        With(state, o =>
        {
            var g = o["g"]!.GetValue<string>().ToCharArray();
            foreach (var (r, c, l) in tiles) g[r * 15 + c] = l;
            o["g"] = new string(g);
        });

    private static JsonElement Read(string state) => JsonDocument.Parse(state).RootElement;

    private static int Score(string state, int seat) => Read(state).GetProperty("s")[seat].GetInt32();

    private static string Play(string state, string move, string actor) => Scrabble.Apply(state, move, actor) ?? throw new Exception($"{actor} could not play {move}");

    [Fact]
    public void A_game_begins_with_two_racks_and_the_rest_of_the_hundred_tiles_in_the_bag()
    {
        var s = Read(Start());
        Assert.Equal(7, s.GetProperty("r")[0].GetString()!.Length);
        Assert.Equal(7, s.GetProperty("r")[1].GetString()!.Length);
        var all = s.GetProperty("r")[0].GetString() + s.GetProperty("r")[1].GetString() + s.GetProperty("q").GetString();
        Assert.Equal(100, all.Length);
        Assert.Equal(2, all.Count(c => c == '?'));
        Assert.Equal(12, all.Count(c => c == 'E'));
        Assert.Equal(1, all.Count(c => c == 'Q'));
        Assert.Equal(187, all.Sum(c => c == '?' ? 0 : "AEIOULNSTR".Contains(c) ? 1 : "DG".Contains(c) ? 2 : "BCMP".Contains(c) ? 3 : "FHVWY".Contains(c) ? 4 : c == 'K' ? 5 : "JX".Contains(c) ? 8 : 10));
        Assert.Equal(Alice, s.GetProperty("p")[0].GetString());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("p")[1].ValueKind);
    }

    [Fact]
    public void The_same_seed_gives_the_same_bag_and_another_seed_another()
    {
        Assert.Equal(Start("0123abcd"), Start("0123abcd"));
        Assert.NotEqual(Start("0123abcd"), Start("0123abce"));
        Assert.Null(Scrabble.Begin("not hex", Alice));
        Assert.Null(Scrabble.Begin(new string('a', 33), Alice));
    }

    [Fact]
    public void The_first_word_goes_through_the_star_and_doubles()
    {
        var s = Rack(Start(), "HELLOAB");
        s = Play(s, "h8>HELLO", Alice);
        Assert.Equal(18, Score(s, 0));                      // (4+1+1+1+1*2 on the double letter) x2 on the star
        Assert.Equal(7, Read(s).GetProperty("r")[0].GetString()!.Length);   // the five used were drawn again
        Assert.Equal(1, Read(s).GetProperty("t").GetInt32());
    }

    [Fact]
    public void A_blank_scores_nothing_and_a_seven_tile_play_scores_fifty_more()
    {
        var blank = Play(Rack(Start(), "H?LLOAB"), "h8>HeLLO", Alice);
        Assert.Equal(16, Score(blank, 0));
        var bingo = Play(Rack(Start(), "RETAINS"), "h8>RETAINS", Alice);
        Assert.Equal(66, Score(bingo, 0));                  // (7 + 1 on the double letter) x2 + 50
    }

    [Theory]
    [InlineData("a1>HELLO")]       // not through the star
    [InlineData("h8>HELLOX")]      // a tile that is not on the rack
    [InlineData("h8>H")]           // one tile makes no word
    [InlineData("h8>hELLO")]       // a blank, and there is none
    [InlineData("k8>HELLO")]       // not through the star
    [InlineData("m8>HELLO")]       // runs off the board
    [InlineData("h16>HELLO")]      // no such row
    [InlineData("p8>HELLO")]       // no such column
    [InlineData("swap HELLO")]     // the bag is full, but these are not all on the rack once the first is gone... see below
    [InlineData("nonsense")]
    public void A_play_that_is_not_allowed_is_refused(string move)
    {
        var s = Rack(Start(), "HELLOAB");
        if (move == "swap HELLO") s = Rack(Start(), "HELOAB?");
        Assert.Null(Scrabble.Apply(s, move, Alice));
    }

    [Fact]
    public void Later_plays_use_what_is_on_the_board_and_have_to_touch_it()
    {
        var s = Play(Rack(Start(), "HELLOAB"), "h8>HELLO", Alice);
        s = Rack(s, "AAAAAAA", "WTAAAAA");
        // "WET" down through the E: the tiles W and T are new, the E is already there; two double letters.
        var next = Play(s, "i7vWET", Bob);
        Assert.Equal(11, Score(next, 1));
        Assert.Equal(Bob, Read(next).GetProperty("p")[1].GetString());        // the second player has taken their seat
        // The same word must name the E that is there, and must touch something.
        Assert.Null(Scrabble.Apply(s, "i7vWAT", Bob));
        Assert.Null(Scrabble.Apply(s, "a1>WT", Bob));
        Assert.Null(Scrabble.Apply(s, "a3>WT", Bob));
    }

    [Fact]
    public void A_word_made_longer_is_scored_whole_without_the_old_squares_counting_again()
    {
        var s = Play(Rack(Start(), "HELLOAB"), "h8>HELLO", Alice);
        s = Rack(s, "AAAAAAA", "SAAAAAA");
        Assert.Equal(9, Score(Play(s, "h8>HELLOS", Bob), 1));
        Assert.Null(Scrabble.Apply(s, "m8>S", Bob));                           // it has to say the whole word
    }

    [Fact]
    public void A_tile_that_makes_other_words_scores_them_too()
    {
        // HE on row 8 from the star; a play under it makes two-letter words down: A under H, and E under E would too.
        var s = Play(Rack(Start(), "HEAAAAA"), "h8>HE", Alice);
        s = Rack(s, "AAAAAAA", "AEAAAAA");
        var next = Play(s, "h9>AE", Bob);
        // AE across: 1 + 1x2 (the E is on a double letter) = 3; HA down: 4 + 1 = 5; EE down: 1 + 1x2 = 3.
        Assert.Equal(3 + 5 + 3, Score(next, 1));
    }

    [Fact]
    public void Turns_belong_to_the_players_and_the_second_seat_goes_to_the_first_other_player()
    {
        var s = Rack(Start(), "HELLOAB");
        Assert.Null(Scrabble.Apply(s, "h8>HELLO", Bob));                        // white's turn
        var next = Play(s, "h8>HELLO", Alice);
        Assert.Null(Scrabble.Apply(next, "pass", Alice));                       // not again
        var passed = Play(next, "pass", Bob);
        Assert.Null(Scrabble.Apply(passed, "pass", "carol"));                   // seat taken, and not their turn anyway
        Assert.Null(Scrabble.Apply(Play(passed, "pass", Alice), "pass", "carol"));
    }

    [Fact]
    public void A_swap_exchanges_tiles_with_the_bag_and_costs_the_turn()
    {
        var s = Rack(Start(), "ABCDEFG");
        var next = Play(s, "swap ABC", Alice);
        var r = Read(next);
        Assert.Equal(7, r.GetProperty("r")[0].GetString()!.Length);
        Assert.Equal(Read(s).GetProperty("q").GetString()!.Length, r.GetProperty("q").GetString()!.Length);
        Assert.Equal(1, r.GetProperty("z").GetInt32());
        Assert.Equal(1, r.GetProperty("t").GetInt32());
        Assert.Null(Scrabble.Apply(s, "swap AAA", Alice));                      // not on the rack
        Assert.Null(Scrabble.Apply(With(s, o => o["q"] = "ABCDEF"), "swap A", Alice));   // fewer than seven in the bag
    }

    [Fact]
    public void Six_turns_in_a_row_with_no_points_end_the_game_and_the_tiles_left_count_against_each()
    {
        var s = Rack(Start(), "AAAAAAA", "ZZZZZZZ");        // 7 and 70 points of tiles
        string[] who = { Alice, Bob, Alice, Bob, Alice, Bob };
        foreach (var a in who) s = Play(s, "pass", a);
        var r = Read(s);
        Assert.Equal("passes", r.GetProperty("y").GetString());
        Assert.Equal(-7, Score(s, 0));
        Assert.Equal(-70, Score(s, 1));
        Assert.Equal("0", r.GetProperty("x").GetString());
        Assert.Null(Scrabble.Apply(s, "pass", Alice));
        var outcome = Scrabble.Outcome(s)!;
        Assert.Equal(Alice, outcome.Winner);
        Assert.Equal(new[] { Alice, Bob }, outcome.Players);
    }

    [Fact]
    public void Going_out_ends_the_game_and_moves_the_rest_of_the_tiles_to_the_one_who_went_out()
    {
        var s = With(Rack(Start(), "A", "QZ"), o => o["q"] = "");
        s = Board(s, (7, 7, 'H'));
        s = Play(s, "h8>HA", Alice);
        var r = Read(s);
        Assert.Equal("out", r.GetProperty("y").GetString());
        Assert.Equal(5 + 20, Score(s, 0));
        Assert.Equal(-20, Score(s, 1));
        Assert.Equal("0", r.GetProperty("x").GetString());
    }

    [Fact]
    public void Resigning_gives_the_win_to_the_other_player_whoever_is_to_move_and_a_draw_has_no_winner()
    {
        var seated = With(Rack(Start(), "HELLOAB"), o => o["p"] = new JsonArray(Alice, Bob));
        var s = Play(seated, "h8>HELLO", Alice);
        var resigned = Play(s, "resign", Alice);          // not their turn, but they may still give up
        Assert.Equal("1", Read(resigned).GetProperty("x").GetString());
        Assert.Equal("resign", Read(resigned).GetProperty("y").GetString());
        Assert.Equal(Bob, Scrabble.Outcome(resigned)!.Winner);
        Assert.Null(Scrabble.Apply(resigned, "pass", Bob));
    }

    [Fact]
    public void An_unscored_game_has_no_outcome_until_both_have_played()
    {
        Assert.Null(Scrabble.Outcome(Start()));
        var s = Play(Start(), "resign", Alice);
        Assert.Null(Scrabble.Outcome(s));                  // black never moved: nothing to count
        var tie = With(Rack(Start(), "AAAAAAA", "AAAAAAA"), o => { o["p"] = new JsonArray(Alice, Bob); });
        foreach (var a in new[] { Alice, Bob, Alice, Bob, Alice, Bob }) tie = Play(tie, "pass", a);
        var outcome = Scrabble.Outcome(tie)!;
        Assert.Null(outcome.Winner);                       // 7 against 7: a draw
    }

    [Fact]
    public void Taps_on_the_rack_and_the_board_make_a_play()
    {
        var s = Rack(Start(), "HELLOAB");
        var selection = new List<string>();
        string? move = null;
        foreach (var cell in new[] { "r0", "b112", "r1", "b113" })
        {
            var tapped = Scrabble.Tap(s, selection, cell, Alice);
            selection = tapped.Selection.ToList();
            move = tapped.Move;
        }
        Assert.Null(move);
        var view = Scrabble.View(s, selection, Alice);
        Assert.Equal("H", view.Cells[112].Text);
        Assert.Equal("E", view.Cells[113].Text);
        Assert.Contains(view.Buttons, b => b.Id == "!play");
        var done = Scrabble.Tap(s, selection, "!play", Alice);
        Assert.Equal("h8>HE", done.Move);
        Assert.Empty(done.Selection);
    }

    [Fact]
    public void A_blank_asks_which_letter_it_stands_for()
    {
        var s = Rack(Start(), "?ELLOAB");
        var tapped = Scrabble.Tap(s, new List<string>(), "r0", Alice);
        var view = Scrabble.View(s, tapped.Selection, Alice);
        Assert.Contains(view.Cells, c => c.Id == "LZ");
        Assert.True(view.Cells.Count <= 256);
        var picked = Scrabble.Tap(s, tapped.Selection, "LH", Alice);
        var placed = Scrabble.Tap(s, picked.Selection, "b112", Alice);
        var next = Scrabble.Tap(s, new List<string>(), "r1", Alice);       // E
        var placed2 = Scrabble.Tap(s, Scrabble.Tap(s, next.Selection, "b113", Alice).Selection.Concat(placed.Selection).Distinct().ToList(), "!play", Alice);
        Assert.Equal("h8>hE", placed2.Move);        // the blank is written in lower case
    }

    [Fact]
    public void Tiles_that_are_not_in_one_line_or_a_play_that_is_not_allowed_are_explained_and_kept()
    {
        var s = Rack(Start(), "HELLOAB");
        var sel = new List<string>();
        foreach (var cell in new[] { "r0", "b112", "r1", "b128" }) sel = Scrabble.Tap(s, sel, cell, Alice).Selection.ToList();
        var bad = Scrabble.Tap(s, sel, "!play", Alice);
        Assert.Null(bad.Move);
        Assert.Contains(bad.Selection, e => e.StartsWith("!"));
        Assert.Contains("one row or one column", Scrabble.View(s, bad.Selection, Alice).Status);
        Assert.Equal(2, bad.Selection.Count(e => e.StartsWith("p")));
        var recalled = Scrabble.Tap(s, bad.Selection, "!recall", Alice);
        Assert.Empty(recalled.Selection);
    }

    [Fact]
    public void You_see_your_own_rack_and_a_watcher_sees_none()
    {
        var s = Rack(Start(), "HELLOAB", "QZQZQZQ");
        var mine = Scrabble.View(s, new List<string>(), Alice);
        Assert.Equal(new[] { "H", "E", "L", "L", "O", "A", "B" }, mine.Cells.Skip(225).Where(c => c.Id.StartsWith("r")).Select(c => c.Text));
        var theirs = Scrabble.View(s, new List<string>(), Bob);
        Assert.DoesNotContain(theirs.Cells.Skip(225), c => c.Text == "H");
        Assert.Contains(theirs.Cells.Skip(225), c => c.Text == "Q");
        var played = Play(s, "pass", Alice);
        played = Play(played, "pass", Bob);
        var watcher = Scrabble.View(played, new List<string>(), "carol");
        Assert.DoesNotContain(watcher.Cells.Skip(225), c => c.Id.StartsWith("r"));
        Assert.Empty(watcher.Buttons);
        Assert.Equal(15, watcher.Columns);
        Assert.Equal(240, watcher.Cells.Count);
    }

    [Fact]
    public async Task A_game_is_one_message_and_its_words_name_it_for_a_version_without_the_plugin()
    {
        Assert.Contains("Scrabble", Scrabble.Words("", "alice"));
        Assert.Equal("scrabble", Scrabble.Id);
        await Task.CompletedTask;
    }
}
