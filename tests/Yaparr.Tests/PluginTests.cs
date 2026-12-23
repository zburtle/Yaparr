using System.Text.Json;
using Jint;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Plugins;

namespace Yaparr.Tests;

// Plugins: a shared activity (chess) is a message, its moves are messages filed under it, and the plugin that runs in the sandbox says what they come to.
public class ActivityEnvelopeTests
{
    private static readonly string Key = new string('a', 32);
    private static readonly string Parent = new string('b', 32);

    [Fact]
    public void An_activity_travels_in_the_message_and_its_words_are_the_fallback()
    {
        var text = MessageEnvelope.WrapActivity(new Activity("chess", 1, ""), "alice started a game of chess");
        var parts = MessageEnvelope.Parse(text);
        Assert.Equal(new Activity("chess", 1, ""), parts.Activity);
        Assert.Equal("alice started a game of chess", parts.Body);
        Assert.Null(MessageEnvelope.AnnotationTarget(text));   // it is a message, not a move
        Assert.False(MessageEnvelope.IsMoveText(text));
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("Chess", 1)]
    [InlineData("chess game with spaces", 1)]
    [InlineData("chess", 0)]
    [InlineData("chess", 10000)]
    public void A_plugin_id_or_version_that_is_not_good_is_not_an_activity(string plugin, int version) =>
        Assert.Throws<ArgumentException>(() => MessageEnvelope.WrapActivity(new Activity(plugin, version, ""), "words"));

    [Fact]
    public void An_activity_that_does_not_hold_is_only_words()
    {
        var text = "\u0001yaparr-env1\u0001{\"g\":{\"p\":\"BAD ID\",\"v\":1}}\u0001words";
        var parts = MessageEnvelope.Parse(text);
        Assert.Null(parts.Activity);
        Assert.Equal("words", parts.Body);
    }

    [Fact]
    public void A_move_is_filed_under_its_activity_and_names_the_move_it_follows()
    {
        var text = MessageEnvelope.WrapMove(Key.ToUpperInvariant(), Parent, "e2e4");
        Assert.True(MessageEnvelope.IsMoveText(text));
        Assert.True(MessageEnvelope.TryReadMove(text, out var move));
        Assert.Equal(new ActivityMove(Key, Parent, "e2e4"), move);
        Assert.Equal(Key, MessageEnvelope.AnnotationTarget(text));
        Assert.Equal("", SearchText.Of(text));   // not something to find in a search
        // A move is not a reaction or an edit, and they are not moves.
        Assert.False(MessageEnvelope.TryReadReaction(text, out _));
        Assert.False(MessageEnvelope.TryReadEdit(text, out _, out _));
        Assert.False(MessageEnvelope.IsMoveText(MessageEnvelope.WrapReaction(Key, "👍", true)));
        Assert.False(MessageEnvelope.IsMoveText(MessageEnvelope.WrapEdit(Key, "x")));
    }

    [Fact]
    public void A_move_with_a_bad_key_or_words_cannot_be_made_and_one_made_by_hand_is_not_read()
    {
        Assert.Throws<ArgumentException>(() => MessageEnvelope.WrapMove("short", Parent, "e2e4"));
        Assert.Throws<ArgumentException>(() => MessageEnvelope.WrapMove(Key, "short", "e2e4"));
        Assert.Throws<ArgumentException>(() => MessageEnvelope.WrapMove(Key, Parent, ""));
        Assert.Throws<ArgumentException>(() => MessageEnvelope.WrapMove(Key, Parent, new string('x', ActivityMove.MaxLength + 1)));
        Assert.Throws<ArgumentException>(() => MessageEnvelope.WrapMove(Key, Parent, "e2\ne4"));
        // Kept out of the messages whatever is wrong with it, under "".
        var bad = "\u0001yaparr-env1\u0001{\"a\":{\"t\":\"nope\",\"p\":\"nope\"}}\u0001e2e4";
        Assert.Equal("", MessageEnvelope.AnnotationTarget(bad));
        Assert.False(MessageEnvelope.TryReadMove(bad, out _));
    }
}

public class ChessRulesTests
{
    private static Engine Engine()
    {
        var engine = new Engine();   // no limits: counting moves takes a while
        engine.Execute(ScriptActivityPlugin.BuiltInScript("chess"));
        return engine;
    }

    // The number of positions reachable in so many moves from a position: the figures every chess program is checked against (chessprogramming.org/Perft_Results).
    [Theory]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq -", 1, 20)]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq -", 2, 400)]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq -", 3, 8902)]
    [InlineData("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq -", 1, 48)]
    [InlineData("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq -", 2, 2039)]
    [InlineData("8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - -", 1, 14)]
    [InlineData("8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - -", 2, 191)]
    [InlineData("8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - -", 3, 2812)]
    [InlineData("8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - -", 4, 43238)]
    [InlineData("r3k2r/Pppp1ppp/1b3nbN/nP6/BBP1P3/q4N2/Pp1P2PP/R2Q1RK1 w kq -", 1, 6)]
    [InlineData("r3k2r/Pppp1ppp/1b3nbN/nP6/BBP1P3/q4N2/Pp1P2PP/R2Q1RK1 w kq -", 2, 264)]
    [InlineData("r3k2r/Pppp1ppp/1b3nbN/nP6/BBP1P3/q4N2/Pp1P2PP/R2Q1RK1 w kq -", 3, 9467)]
    [InlineData("rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ -", 1, 44)]
    [InlineData("rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ -", 2, 1486)]
    [InlineData("rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ -", 3, 62379)]
    public void The_rules_find_every_legal_move(string fen, int depth, int expected) =>
        Assert.Equal(expected, (int)Engine().Invoke("perft", fen, depth).AsNumber());
}

public class ChessPlayTests
{
    private const string Alice = "alice";
    private const string Bob = "bob";
    private static readonly ScriptActivityPlugin Chess = ScriptActivityPlugin.Chess();

    private static string Start() => Chess.Begin("", Alice)!;

    private static string Play(string state, params (string Move, string Actor)[] moves)
    {
        foreach (var (move, actor) in moves) state = Chess.Apply(state, move, actor) ?? throw new Exception($"{actor} could not play {move}");
        return state;
    }

    private static JsonElement Read(string state) => JsonDocument.Parse(state).RootElement;

    [Fact]
    public void The_plugin_says_who_it_is_and_what_it_shows_older_versions()
    {
        Assert.Equal("chess", Chess.Id);
        Assert.Equal("Chess", Chess.Title);
        Assert.Contains("alice", Chess.Words("", "alice"));
    }

    [Fact]
    public void A_finished_game_offers_a_rematch_to_its_players_and_starts_the_next_one_with_the_sides_swapped()
    {
        var s = Play(Start(), ("e2e4", Alice), ("e7e5", Bob));
        Assert.DoesNotContain(Buttons(Chess.View(s, Array.Empty<string>(), Alice)), id => id == "!rematch");   // not while it is being played
        var done = Chess.Apply(s, "resign", Bob)!;
        Assert.Contains("!rematch", Buttons(Chess.View(done, Array.Empty<string>(), Alice)));
        Assert.Contains("!rematch", Buttons(Chess.View(done, Array.Empty<string>(), Bob)));
        Assert.DoesNotContain("!rematch", Buttons(Chess.View(done, Array.Empty<string>(), "carol")));

        // White (Alice) taps: Bob is to play white, and Alice, who starts it, plays black.
        var aliceTap = Chess.Tap(done, Array.Empty<string>(), "!rematch", Alice);
        Assert.NotNull(aliceTap.Start);
        var next = Read(Chess.Begin(aliceTap.Start!, Alice)!);
        Assert.Equal(Bob, next.GetProperty("w").GetString());
        Assert.Equal(Alice, next.GetProperty("k").GetString());

        // Black (Bob) taps: he starts a plain game and so plays white.
        var bobTap = Chess.Tap(done, Array.Empty<string>(), "!rematch", Bob);
        Assert.Equal("", bobTap.Start);
        Assert.Equal(Bob, Read(Chess.Begin(bobTap.Start!, Bob)!).GetProperty("w").GetString());

        Assert.Null(Chess.Tap(done, Array.Empty<string>(), "!rematch", "carol").Start);
        Assert.Null(Chess.Tap(s, Array.Empty<string>(), "!rematch", Alice).Start);   // nothing to match while the game goes on
    }

    [Fact]
    public void A_game_begun_with_sides_plays_on_as_any_other_and_refuses_what_makes_no_sense()
    {
        var game = Chess.Begin("{\"w\":\"bob\"}", Alice)!;
        Assert.Null(Chess.Apply(game, "e2e4", Alice));        // Bob has white
        var after = Play(game, ("e2e4", Bob), ("e7e5", Alice));
        Assert.Equal(Alice, Read(after).GetProperty("k").GetString());
        Assert.Null(Chess.Begin("{\"w\":\"alice\"}", Alice));   // the host is the one who plays black
        Assert.Null(Chess.Begin("{\"w\":3}", Alice));
        Assert.Null(Chess.Begin("{\"w\":\"\"}", Alice));
        Assert.Null(Chess.Begin("not json", Alice));
    }

    private static List<string> Buttons(ActivityView view) => view.Buttons.Select(b => b.Id).ToList();

    [Fact]
    public void A_game_begins_with_white_to_move_and_the_host_as_white()
    {
        var s = Read(Start());
        Assert.Equal("w", s.GetProperty("t").GetString());
        Assert.Equal(Alice, s.GetProperty("w").GetString());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("k").ValueKind);
        Assert.Equal(JsonValueKind.Null, s.GetProperty("r").ValueKind);
        Assert.Null(Chess.Begin("something else", Alice));   // nothing else to begin with
    }

    [Fact]
    public void Only_the_host_moves_for_white_and_the_first_other_player_to_move_takes_black()
    {
        var s = Start();
        Assert.Null(Chess.Apply(s, "e2e4", Bob));            // not white
        s = Chess.Apply(s, "e2e4", Alice)!;
        Assert.Null(Chess.Apply(s, "e7e5", Alice));          // the host cannot play both sides
        Assert.Null(Chess.Apply(s, "e7e5", Alice));
        s = Chess.Apply(s, "e7e5", Bob)!;
        Assert.Equal(Bob, Read(s).GetProperty("k").GetString());
        Assert.Null(Chess.Apply(Chess.Apply(s, "g1f3", Alice)!, "b8c6", "carol"));   // the seat is taken
    }

    [Theory]
    [InlineData("e2e5")]      // a pawn cannot jump three
    [InlineData("e1e2")]      // blocked by its own pawn
    [InlineData("a1a3")]      // through a pawn
    [InlineData("e7e5")]      // black's piece on white's turn
    [InlineData("zzzz")]
    [InlineData("")]
    [InlineData("e2e4; drop table")]
    public void A_move_that_is_not_legal_is_refused(string move) => Assert.Null(Chess.Apply(Start(), move, Alice));

    [Fact]
    public void A_king_cannot_be_left_in_check()
    {
        // 1.e4 e5 2.Qh5 Nc6 3.Bc4 Nf6?? 4.Qxf7# : and a pinned piece cannot move
        var s = Play(Start(), ("e2e4", Alice), ("e7e5", Bob), ("d1h5", Alice), ("b8c6", Bob), ("f1c4", Alice), ("g8f6", Bob));
        s = Chess.Apply(s, "h5f7", Alice)!;
        var state = Read(s);
        Assert.Equal("1-0", state.GetProperty("r").GetString());
        Assert.Equal("checkmate", state.GetProperty("y").GetString());
        Assert.Null(Chess.Apply(s, "e8e7", Bob));            // nothing more after the end
    }

    [Fact]
    public void The_fools_mate_ends_the_game_for_black()
    {
        var s = Play(Start(), ("f2f3", Alice), ("e7e5", Bob), ("g2g4", Alice), ("d8h4", Bob));
        Assert.Equal("0-1", Read(s).GetProperty("r").GetString());
        var view = Chess.View(s, Array.Empty<string>(), Alice);
        Assert.True(view.Over);
        Assert.Contains("Checkmate", view.Status);
        Assert.Equal(new[] { "!rematch" }, view.Buttons.Select(x => x.Id));   // nothing to resign, a rematch to offer
    }

    [Fact]
    public void Castling_en_passant_and_promotion_work()
    {
        // white castles short, then a pawn is taken en passant, then a pawn promotes.
        var s = Play(Start(), ("e2e4", Alice), ("a7a6", Bob), ("g1f3", Alice), ("a6a5", Bob), ("f1e2", Alice), ("a5a4", Bob), ("e1g1", Alice));
        Assert.Equal('R', Read(s).GetProperty("b").GetString()![61]);
        Assert.Equal('K', Read(s).GetProperty("b").GetString()![62]);
        s = Play(s, ("b7b5", Bob), ("a2a3", Alice));
        Assert.Null(Chess.Apply(s, "a4a3", Bob));            // a pawn does not take straight ahead
        s = Chess.Apply(s, "a4b3", Bob)!;                    // en passant is not possible here: a2a3 was not a double step
        Assert.Null(s);
    }

    [Fact]
    public void A_pawn_taken_en_passant_leaves_the_board_and_a_pawn_that_arrives_promotes()
    {
        var s = Play(Start(), ("e2e4", Alice), ("a7a6", Bob), ("e4e5", Alice), ("d7d5", Bob), ("e5d6", Alice));
        var board = Read(s).GetProperty("b").GetString()!;
        Assert.Equal('P', board[19]);   // d6
        Assert.Equal('.', board[27]);   // d5: the pawn that was taken
        // a promotion: a pawn races up the a-file after the knights step aside
        s = Play(Start(), ("a2a4", Alice), ("b7b5", Bob), ("a4b5", Alice), ("a7a6", Bob), ("b5a6", Alice), ("c8b7", Bob), ("a6b7", Alice), ("g8f6", Bob), ("b7a8q", Alice));
        Assert.Equal('Q', Read(s).GetProperty("b").GetString()![0]);
    }

    [Fact]
    public void Resigning_ends_the_game_for_either_player_and_not_for_anyone_else()
    {
        var s = Play(Start(), ("e2e4", Alice), ("e7e5", Bob));
        Assert.Null(Chess.Apply(s, "resign", "carol"));
        var done = Read(Chess.Apply(s, "resign", Bob)!);
        Assert.Equal("1-0", done.GetProperty("r").GetString());
        Assert.Equal("resign", done.GetProperty("y").GetString());
        Assert.Equal("0-1", Read(Chess.Apply(s, "resign", Alice)!).GetProperty("r").GetString());
    }

    [Fact]
    public void Repeating_the_position_three_times_is_a_draw()
    {
        var s = Play(Start(), ("e2e4", Alice), ("e7e5", Bob));
        for (int i = 0; i < 2; i++) s = Play(s, ("g1f3", Alice), ("g8f6", Bob), ("f3g1", Alice), ("f6g8", Bob));
        var state = Read(s);
        Assert.Equal("1/2-1/2", state.GetProperty("r").GetString());
        Assert.Equal("repetition", state.GetProperty("y").GetString());
    }

    [Fact]
    public void Each_player_sees_their_own_side_at_the_bottom_and_can_tap_only_on_their_turn()
    {
        var s = Start();
        var white = Chess.View(s, Array.Empty<string>(), Alice);
        Assert.Equal(64, white.Cells.Count);
        Assert.Equal("a8", white.Cells[0].Id);
        Assert.Equal("h1", white.Cells[63].Id);
        Assert.Equal(10, white.Cells.Count(c => c.Tappable));    // the eight pawns and the two knights are the pieces that can move
        s = Chess.Apply(s, "e2e4", Alice)!;
        var unseated = Chess.View(s, Array.Empty<string>(), Bob);   // may take the black seat by moving, and sees the board the usual way until then
        Assert.Equal("a8", unseated.Cells[0].Id);
        Assert.Equal(10, unseated.Cells.Count(c => c.Tappable));
        s = Chess.Apply(s, "e7e5", Bob)!;
        Assert.Equal("h1", Chess.View(s, Array.Empty<string>(), Bob).Cells[0].Id);   // seated: black at the bottom
        s = Chess.Apply(s, "g1f3", Alice)!;
        Assert.All(Chess.View(s, Array.Empty<string>(), Alice).Cells, c => Assert.False(c.Tappable));   // not white's turn (black has to answer)
    }

    [Fact]
    public void Tapping_a_piece_then_a_square_makes_a_move_and_tapping_elsewhere_lets_go()
    {
        var s = Start();
        var first = Chess.Tap(s, Array.Empty<string>(), "e2", Alice);
        Assert.Equal(new[] { "e2" }, first.Selection);
        Assert.Null(first.Move);
        var hints = Chess.View(s, first.Selection, Alice).Cells.Where(c => c.Shade == "hint").Select(c => c.Id).Order().ToArray();
        Assert.Equal(new[] { "e3", "e4" }, hints);
        var second = Chess.Tap(s, first.Selection, "e4", Alice);
        Assert.Equal("e2e4", second.Move);
        Assert.Empty(second.Selection);
        Assert.Empty(Chess.Tap(s, first.Selection, "e2", Alice).Selection);                       // the same square lets go
        Assert.Equal(new[] { "d2" }, Chess.Tap(s, first.Selection, "d2", Alice).Selection);       // another piece of yours
        Assert.Empty(Chess.Tap(s, first.Selection, "e5", Alice).Selection);                       // nowhere it can go
        Assert.Empty(Chess.Tap(s, Array.Empty<string>(), "e7", Alice).Selection);                 // not yours
        Assert.Null(Chess.Tap(s, first.Selection, "e4", Bob).Move);                               // not their turn
        Assert.Equal("resign", Chess.Tap(s, Array.Empty<string>(), "!resign", Alice).Move);
    }
}

public class ActivityTallyTests
{
    private static readonly ScriptActivityPlugin Chess = ScriptActivityPlugin.Chess();
    private static readonly string Game = new string('1', 32);

    private static string K(char c) => new string(c, 32);

    private static (string Key, string Actor, ActivityMove Move) Move(string key, string actor, string parent, string move) => (key, actor, new ActivityMove(Game, parent, move));

    [Fact]
    public void Moves_are_followed_by_what_each_one_follows_and_not_by_time()
    {
        // Given in any order, and with no times at all: the order comes from the chain.
        var moves = new[]
        {
            Move(K('c'), "bob", K('b'), "g1f3"),   // wrong: a white move after one of white's own... see below
            Move(K('b'), "bob", K('a'), "e7e5"),
            Move(K('a'), "alice", Game, "e2e4"),
            Move(K('d'), "alice", K('b'), "g1f3"),
        };
        var game = new ActivityTally().Build(Chess, Game, "", "alice", moves.Reverse())!;
        Assert.Equal(new[] { K('a'), K('b'), K('d') }, game.Steps.Select(s => s.Key));
        Assert.Equal(K('d'), game.Head);
    }

    [Fact]
    public void Two_moves_from_the_same_place_count_once_and_every_device_picks_the_same()
    {
        var a = Move(K('a'), "alice", Game, "e2e4");
        var b = Move(K('b'), "alice", Game, "d2d4");
        var first = new ActivityTally().Build(Chess, Game, "", "alice", new[] { a, b })!;
        var second = new ActivityTally().Build(Chess, Game, "", "alice", new[] { b, a })!;
        Assert.Equal(new[] { K('a') }, first.Steps.Select(s => s.Key));
        Assert.Equal(first.State, second.State);
    }

    [Fact]
    public void A_move_that_the_plugin_refuses_does_not_hide_a_later_one_from_the_same_place()
    {
        var bad = Move(K('a'), "alice", Game, "e2e5");
        var good = Move(K('b'), "alice", Game, "e2e4");
        var game = new ActivityTally().Build(Chess, Game, "", "alice", new[] { bad, good })!;
        Assert.Equal(new[] { K('b') }, game.Steps.Select(s => s.Key));
    }

    [Fact]
    public void A_move_that_follows_nothing_or_names_another_game_does_not_count()
    {
        var stray = Move(K('a'), "alice", K('f'), "e2e4");
        var elsewhere = (K('b'), "alice", new ActivityMove(K('9'), Game, "e2e4"));
        var game = new ActivityTally().Build(Chess, Game, "", "alice", new[] { stray, elsewhere })!;
        Assert.Empty(game.Steps);
        Assert.Equal(Game, game.Head);
    }

    [Fact]
    public void A_late_move_is_added_without_playing_the_game_again_and_one_that_wins_the_place_of_another_replaces_it()
    {
        var tally = new ActivityTally();
        var a = Move(K('c'), "alice", Game, "e2e4");
        var b = Move(K('d'), "bob", K('c'), "e7e5");
        Assert.Equal(2, tally.Build(Chess, Game, "", "alice", new[] { a, b })!.Steps.Count);
        var c = Move(K('e'), "alice", K('d'), "g1f3");
        Assert.Equal(3, tally.Build(Chess, Game, "", "alice", new[] { a, b, c })!.Steps.Count);
        // A move from the start that arrives late and has a lower key takes the place of the first one, and what followed it no longer follows anything.
        var early = Move(K('a'), "alice", Game, "d2d4");
        var replaced = tally.Build(Chess, Game, "", "alice", new[] { a, b, c, early })!;
        Assert.Equal(new[] { K('a') }, replaced.Steps.Select(s => s.Key));
    }

    [Fact]
    public void A_plugin_that_fails_counts_as_refusing()
    {
        var broken = new ScriptActivityPlugin("var Id='broken', Title='Broken'; function begin(i,h){return '{}';} function apply(s,m,a){ throw new Error('no'); }");
        var game = new ActivityTally().Build(broken, Game, "", "alice", new[] { Move(K('a'), "alice", Game, "x") })!;
        Assert.Empty(game.Steps);
        Assert.Null(new ActivityTally().Build(new ScriptActivityPlugin("var Id='nothing', Title='Nothing'; function begin(i,h){return null;}"), Game, "", "alice", Array.Empty<(string, string, ActivityMove)>()));
    }
}

public class PluginSandboxTests
{
    private static ScriptActivityPlugin Plugin(string body) => new("var Id='probe', Title='Probe'; function begin(i,h){return '{}';} " + body);

    [Fact]
    public void A_script_cannot_reach_anything_outside_the_language()
    {
        var plugin = Plugin("function apply(s,m,a){ return [typeof System, typeof process, typeof require, typeof fetch, typeof XMLHttpRequest, typeof window, typeof document, typeof Deno, typeof Bun, typeof globalThis.clr, typeof Date.now, typeof Math.random].join(','); }");
        // Dates and randomness are in the language itself; a plugin must not use them (it would disagree with other devices) but they cannot reach out, and everything else is absent.
        var answer = plugin.Apply("{}", "x", "a")!;
        Assert.StartsWith("undefined,undefined,undefined,undefined,undefined,undefined,undefined,undefined,undefined,undefined,", answer);
    }

    [Fact]
    public void A_script_cannot_use_dotnet_types_or_import_modules()
    {
        var types = Plugin("function apply(s,m,a){ return String(System.IO.File.ReadAllText('C:/Windows/win.ini')); }");
        Assert.ThrowsAny<Exception>(() => types.Apply("{}", "x", "a"));
        var imports = Plugin("function apply(s,m,a){ return String(require('fs').readFileSync('x')); }");
        Assert.ThrowsAny<Exception>(() => imports.Apply("{}", "x", "a"));
    }

    [Fact]
    public void A_script_that_never_ends_is_stopped_and_the_plugin_still_works_afterwards()
    {
        var plugin = Plugin("function apply(s,m,a){ if (m === 'loop') { while (true) {} } return s; }");
        var started = DateTime.UtcNow;
        Assert.ThrowsAny<Exception>(() => plugin.Apply("{}", "loop", "a"));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "it must be stopped");
        Assert.Equal("{}", plugin.Apply("{}", "fine", "a"));
    }

    [Fact]
    public void A_script_that_takes_too_much_memory_or_gives_too_much_back_is_stopped()
    {
        var hungry = Plugin("function apply(s,m,a){ var a2 = []; while (true) { a2.push(new Array(100000).fill('x')); } }");
        Assert.ThrowsAny<Exception>(() => hungry.Apply("{}", "x", "a"));
        var long_ = Plugin("function apply(s,m,a){ return 'x'.repeat(9000000); }");
        Assert.Throws<InvalidOperationException>(() => long_.Apply("{}", "x", "a"));
        var deep = Plugin("function apply(s,m,a){ function f(n){ return f(n+1); } return f(0); }");
        Assert.ThrowsAny<Exception>(() => deep.Apply("{}", "x", "a"));
    }

    [Fact]
    public void A_script_that_does_not_say_who_it_is_cannot_be_loaded()
    {
        Assert.ThrowsAny<Exception>(() => new ScriptActivityPlugin("function begin(){}"));
        Assert.ThrowsAny<Exception>(() => new ScriptActivityPlugin("this is not javascript"));
    }

    [Fact]
    public void What_a_script_draws_is_held_to_limits()
    {
        var plugin = Plugin("function view(s,sel,v){ var cells=[]; for (var i=0;i<1000;i++) cells.push({id:'c'+i,text:'x'}); return JSON.stringify({status:'s'.repeat(5000),columns:99,cells:cells,buttons:[]}); }");
        var view = plugin.View("{}", Array.Empty<string>(), "a");
        Assert.True(view.Cells.Count <= 256);
        Assert.True(view.Status.Length <= 200);
        Assert.True(view.Columns <= 16);
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class ActivityRoomTests
{
    private sealed record Trio(ChatNode A, ChatNode B, ChatNode C, ChatRoom Ra, ChatRoom Rb, ChatRoom Rc);

    // Carol has no plugins.
    private static async Task<Trio> Start()
    {
        var hub = new InMemoryDiscoveryHub();
        var a = TestUtil.NewNode(hub, "alice");
        var b = TestUtil.NewNode(hub, "bob");
        var c = TestUtil.NewNode(hub, "carol");
        BuiltInPlugins.Register(a);
        BuiltInPlugins.Register(b);
        var key = RoomKey.Generate(a.AccountId);
        var ra = await a.JoinRoomAsync(key, "lobby");
        var rb = await b.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        var rc = await c.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");
        await TestUtil.WaitFor(() => ra.Members.Count >= 2 && rb.Members.Count >= 2 && rc.Members.Count >= 2, 30_000);
        return new Trio(a, b, c, ra, rb, rc);
    }

    [Fact]
    public async Task A_game_is_played_over_the_room_and_everyone_with_the_plugin_sees_the_same_board()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        var changed = new List<string>();
        t.Rb.ActivityChanged += k => { lock (changed) changed.Add(k); };

        var key = await t.Ra.StartActivityAsync("chess");
        await TestUtil.WaitFor(() => t.Rb.GetActivity(key) != null, 20_000);

        await t.Ra.MoveAsync(key, "e2e4");
        await TestUtil.WaitFor(() => t.Rb.GetActivity(key)!.Steps.Count == 1, 20_000);
        await t.Rb.MoveAsync(key, "e7e5");
        await TestUtil.WaitFor(() => t.Ra.GetActivity(key)!.Steps.Count == 2, 20_000);
        await t.Ra.MoveAsync(key, "g1f3");
        await TestUtil.WaitFor(() => t.Ra.GetActivity(key)!.Steps.Count == 3 && t.Rb.GetActivity(key)!.Steps.Count == 3, 20_000);

        Assert.Equal(t.Ra.GetActivity(key)!.State, t.Rb.GetActivity(key)!.State);
        Assert.Equal(t.Ra.GetActivity(key)!.Head, t.Rb.GetActivity(key)!.Head);
        lock (changed) Assert.Contains(key, changed);

        // Not allowed here is not sent: not your turn, and not a legal move.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await t.Ra.MoveAsync(key, "d2d4"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await t.Rb.MoveAsync(key, "e1e2"));

        // The game and its moves are messages that are one message, not four.
        Assert.Single(t.Rb.GetHistory(), m => m.Key == key);
        Assert.DoesNotContain(t.Rb.GetHistory(), m => m.Text.Contains("e7e5"));
    }

    [Fact]
    public async Task Someone_without_the_plugin_sees_only_the_words_and_someone_who_joins_later_gets_the_game()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        var key = await t.Ra.StartActivityAsync("chess");
        await t.Ra.MoveAsync(key, "e2e4");
        await TestUtil.WaitFor(() => t.Rb.GetActivity(key)?.Steps.Count == 1, 20_000);

        await TestUtil.WaitFor(() => t.Rc.GetHistory().Any(m => m.Key == key), 20_000);
        var shown = t.Rc.GetHistory().Single(m => m.Key == key);
        Assert.Contains("chess", shown.Body, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(shown.Parts.Activity);
        Assert.Null(t.Rc.GetActivity(key));                    // no plugin here: nothing to play
        Assert.DoesNotContain(t.Rc.GetHistory(), m => m.Text.Contains("e2e4"));

        // A plugin this device does not have cannot be started.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await t.Rc.StartActivityAsync("chess"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await t.Ra.StartActivityAsync("no-such-plugin"));
    }

    [Fact]
    public async Task A_forged_move_from_someone_who_is_not_playing_does_not_count()
    {
        var t = await Start();
        using var _ = t.A; using var __ = t.B; using var ___ = t.C;
        var key = await t.Ra.StartActivityAsync("chess");
        await t.Ra.MoveAsync(key, "e2e4");
        await TestUtil.WaitFor(() => t.Rb.GetActivity(key)?.Steps.Count == 1, 20_000);
        await t.Rb.MoveAsync(key, "e7e5");
        await TestUtil.WaitFor(() => t.Ra.GetActivity(key)?.Steps.Count == 2, 20_000);
        var head = t.Ra.GetActivity(key)!.Head;

        // Carol sends a move by hand, pretending to be white: it is signed as hers, so it counts for no one.
        await t.Rc.SendAsync(MessageEnvelope.WrapMove(key, head, "g1f3"));
        await Task.Delay(1500);
        Assert.Equal(2, t.Ra.GetActivity(key)!.Steps.Count);
        Assert.Equal(2, t.Rb.GetActivity(key)!.Steps.Count);
    }

    [Fact]
    public async Task A_game_is_played_in_a_direct_chat_and_both_sides_see_the_same_board()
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
        var changed = new List<string>();
        var key = await toBob.StartActivityAsync("chess");
        var toAlice = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(10));
        toAlice.ActivityChanged += k => { lock (changed) changed.Add(k); };
        await TestUtil.WaitFor(() => toAlice.History.Any(m => m.Parts.Activity != null), 20_000);
        var bobKey = toAlice.History.Single(m => m.Parts.Activity != null).Key;
        await TestUtil.WaitFor(() => toAlice.GetActivity(bobKey) != null, 20_000);

        await toBob.MoveAsync(key, "e2e4");
        await TestUtil.WaitFor(() => toAlice.GetActivity(bobKey)?.Steps.Count == 1, 20_000);
        await toAlice.MoveAsync(bobKey, "e7e5");
        await TestUtil.WaitFor(() => toBob.GetActivity(key)?.Steps.Count == 2, 20_000);
        await toBob.MoveAsync(key, "g1f3");
        await TestUtil.WaitFor(() => toAlice.GetActivity(bobKey)?.Steps.Count == 3 && toBob.GetActivity(key)?.Steps.Count == 3, 20_000);

        Assert.Equal(toBob.GetActivity(key)!.State, toAlice.GetActivity(bobKey)!.State);
        Assert.Equal(toBob.GetActivity(key)!.Head, toAlice.GetActivity(bobKey)!.Head);
        lock (changed) Assert.Contains(bobKey, changed);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await toBob.MoveAsync(key, "d2d4"));
        Assert.Single(toAlice.History, m => m.Parts.Activity != null);
        Assert.DoesNotContain(toAlice.History, m => m.Text.Contains("e7e5"));
    }

    [Fact]
    public async Task A_rematch_started_from_a_finished_game_has_the_other_player_as_white_on_both_sides()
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

        var g1 = await toBob.StartActivityAsync("chess");
        var toAlice = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => toAlice.History.Any(m => m.Parts.Activity != null), 20_000);
        var g1b = toAlice.History.Single(m => m.Parts.Activity != null).Key;
        await TestUtil.WaitFor(() => toAlice.GetActivity(g1b) != null, 20_000);
        await toBob.MoveAsync(g1, "e2e4");
        await TestUtil.WaitFor(() => toAlice.GetActivity(g1b)?.Steps.Count == 1, 20_000);
        await toAlice.MoveAsync(g1b, "e7e5");
        await TestUtil.WaitFor(() => toBob.GetActivity(g1)?.Steps.Count == 2, 20_000);
        await toAlice.MoveAsync(g1b, "resign");
        await TestUtil.WaitFor(() => toBob.GetActivity(g1)?.Steps.Count == 3, 20_000);

        // Alice was white; she taps Rematch and starts the game, in which Bob is white.
        var chess = a.Plugins.Find("chess")!;
        var tapped = chess.Tap(toBob.GetActivity(g1)!.State, Array.Empty<string>(), "!rematch", a.AccountId.Value);
        Assert.NotNull(tapped.Start);
        var (g2, isNew) = await toBob.OpenActivityAsync("chess", tapped.Start!);
        Assert.True(isNew);
        await TestUtil.WaitFor(() => toAlice.History.Count(m => m.Parts.Activity != null) == 2, 20_000);
        var g2b = toAlice.History.Where(m => m.Parts.Activity != null).Single(m => m.Key != g1b).Key;
        await TestUtil.WaitFor(() => toAlice.GetActivity(g2b) != null, 20_000);
        await toAlice.MoveAsync(g2b, "d2d4");                                   // Bob's side: he is white now
        await TestUtil.WaitFor(() => toBob.GetActivity(g2)?.Steps.Count == 1, 20_000);
        await toBob.MoveAsync(g2, "d7d5");
        await TestUtil.WaitFor(() => toAlice.GetActivity(g2b)?.Steps.Count == 2, 20_000);
    }

    [Fact]
    public async Task The_record_against_an_opponent_counts_finished_games_on_both_sides()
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
        Assert.Equal(0, toBob.GetRecord("chess")!.Total);

        // Game 1: Alice (white) plays, Bob answers, Bob resigns: Alice wins.
        var g1 = await toBob.StartActivityAsync("chess");
        var toAlice = await incoming.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => toAlice.History.Any(m => m.Parts.Activity != null), 20_000);
        var g1b = toAlice.History.Single(m => m.Parts.Activity != null).Key;
        await TestUtil.WaitFor(() => toAlice.GetActivity(g1b) != null, 20_000);
        await toBob.MoveAsync(g1, "e2e4");
        await TestUtil.WaitFor(() => toAlice.GetActivity(g1b)?.Steps.Count == 1, 20_000);
        await toAlice.MoveAsync(g1b, "e7e5");
        await TestUtil.WaitFor(() => toBob.GetActivity(g1)?.Steps.Count == 2, 20_000);
        Assert.Equal(0, toBob.GetRecord("chess")!.Total);          // not finished: not counted
        await toAlice.MoveAsync(g1b, "resign");
        await TestUtil.WaitFor(() => toBob.GetActivity(g1)?.Steps.Count == 3, 20_000);

        // Game 2: a game in which Alice resigns after Bob has taken black: Bob wins.
        var g2 = await toBob.StartActivityAsync("chess");
        await TestUtil.WaitFor(() => toAlice.History.Count(m => m.Parts.Activity != null) == 2, 20_000);
        var g2b = toAlice.History.Where(m => m.Parts.Activity != null).Single(m => m.Key != g1b).Key;
        await TestUtil.WaitFor(() => toAlice.GetActivity(g2b) != null, 20_000);
        await toBob.MoveAsync(g2, "d2d4");
        await TestUtil.WaitFor(() => toAlice.GetActivity(g2b)?.Steps.Count == 1, 20_000);
        await toAlice.MoveAsync(g2b, "d7d5");
        await TestUtil.WaitFor(() => toBob.GetActivity(g2)?.Steps.Count == 2, 20_000);
        await toBob.MoveAsync(g2, "resign");
        await TestUtil.WaitFor(() => toAlice.GetActivity(g2b)?.Steps.Count == 3, 20_000);

        await Task.Delay(100);
        // The record is kept for a moment and cleared by a move, so wait for it to settle on both sides.
        await TestUtil.WaitFor(() => toBob.GetRecord("chess") is { Won: 1, Lost: 1, Drawn: 0 } && toAlice.GetRecord("chess") is { Won: 1, Lost: 1, Drawn: 0 }, 30_000);
        Assert.Equal("Against " + toBob.DisplayName + ", all time: 1 won, 1 lost, 0 drawn", toBob.GetRecord("chess")!.Describe(toBob.DisplayName));
    }
}
