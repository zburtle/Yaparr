using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>
/// Something the people in a room do together through a plugin, such as a game of chess: the plugin's id, the version of it that was used, and what it needs to begin. It travels as
/// an ordinary shown message (see <see cref="MessageEnvelope.WrapActivity"/>); the moves that follow are messages of their own, filed under it (see <see cref="ActivityMove"/>).
/// </summary>
public sealed record Activity(string Plugin, int Version, string Init)
{
    /// <summary>The longest <see cref="Init"/>.</summary>
    public const int MaxInit = 600;

    /// <summary>Whether the id is lower-case letters, digits, dots, dashes and underscores (at most 32), the version is 1 to 9999 and what it needs to begin is short and has no control characters.</summary>
    public bool IsValid =>
        Plugin.Length is >= 1 and <= 32 && Plugin.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '_')
        && Version is >= 1 and <= 9999 && Init.Length <= MaxInit && !Init.Any(char.IsControl);
}

/// <summary>
/// One move in an <see cref="Activity"/>: the key of the message that started it, the key of the move it follows (the activity's own key for the first) and the move itself, in
/// the words the plugin understands. The order of moves comes from what each one follows, so two people whose clocks disagree still play in the order they saw.
/// </summary>
public sealed record ActivityMove(string Target, string Parent, string Move)
{
    /// <summary>The longest move.</summary>
    public const int MaxLength = 200;

    /// <summary>Whether a move is short and has no control characters (the plugin says whether it means anything).</summary>
    public static bool IsAcceptable(string move) => move.Length is >= 1 and <= MaxLength && !move.Any(char.IsControl);
}

/// <summary>One square (or button) a plugin draws: what to show, how, and the id it gets back when it is tapped.</summary>
/// <param name="Id">What the plugin is told when this is tapped.</param>
/// <param name="Text">What is written on it (a piece, a number, or nothing).</param>
/// <param name="Shade">"light" or "dark" for the two colours of a board, "hint" for a place a piece can go, "last" for what just moved.</param>
/// <param name="Selected">Whether it is the one chosen at the moment.</param>
/// <param name="Tappable">Whether it can be tapped now.</param>
/// <param name="Ink">The colour of what is written on it, "white" or "black", or empty for the usual one.</param>
public sealed record ActivityCell(string Id, string Text, string Shade, bool Selected, bool Tappable, string Ink = "");

/// <summary>What a plugin draws for one person: a line saying what is going on, a grid of cells and some buttons. <see cref="Over"/> is true when nothing more can be done.</summary>
public sealed record ActivityView(string Status, bool Over, int Columns, IReadOnlyList<ActivityCell> Cells, IReadOnlyList<ActivityButton> Buttons)
{
    /// <summary>A small line under the buttons that the app adds (the record against this opponent); not from the plugin.</summary>
    public string Footer { get; init; } = "";
}

/// <summary>How a finished activity ended: who played (accounts) and who won, or null for a draw. Only an activity with two players that is over has one.</summary>
public sealed record ActivityOutcome(IReadOnlyList<string> Players, string? Winner);

/// <summary>Wins, losses and draws of this person against one opponent, over the finished games of one plugin held on this device.</summary>
public sealed record ActivityRecord(int Won, int Lost, int Drawn)
{
    public int Total => Won + Lost + Drawn;

    /// <summary>"Against Bob, all time: 3 won, 1 lost, 2 drawn", or empty when no game has finished.</summary>
    public string Describe(string opponent) => Total == 0 ? "" : $"Against {opponent}, all time: {Won} won, {Lost} lost, {Drawn} drawn";
}

/// <summary>A button under the grid (resigning, say). Tapping it is told to the plugin as a cell with the id given here.</summary>
public sealed record ActivityButton(string Id, string Text);

/// <summary>What a tap does: the cells that are chosen now (kept on this device only), and a move to make when the taps added up to one.</summary>
public sealed record ActivityTap(IReadOnlyList<string> Selection, string? Move);

/// <summary>
/// A plugin that makes a shared activity: it holds no state of its own, so it only has to say what a state is and how it changes. The state is text that only the plugin reads;
/// every device runs the same plugin over the same moves and so comes to the same state. A plugin must be deterministic, with no clock, no randomness and no outside data.
/// </summary>
public interface IActivityPlugin
{
    /// <summary>The id that messages name it by (see <see cref="Activity.IsValid"/>).</summary>
    string Id { get; }

    /// <summary>What it is called, for people ("Chess").</summary>
    string Title { get; }

    /// <summary>The words a version that does not know the plugin shows for the message that starts an activity, from what it needs to begin and the name of the person who started it.</summary>
    string Words(string init, string startedBy);

    /// <summary>The state at the start, or null when what it needs to begin is not good. <paramref name="host"/> is the account that started it.</summary>
    string? Begin(string init, string host);

    /// <summary>The state after <paramref name="actor"/> (an account) makes <paramref name="move"/>, or null when that is not allowed now.</summary>
    string? Apply(string state, string move, string actor);

    /// <summary>What to draw for <paramref name="viewer"/> (an account), with the cells they have chosen so far.</summary>
    ActivityView View(string state, IReadOnlyList<string> selection, string viewer);

    /// <summary>What happens when <paramref name="viewer"/> taps <paramref name="cell"/> with <paramref name="selection"/> already chosen.</summary>
    ActivityTap Tap(string state, IReadOnlyList<string> selection, string cell, string viewer);

    /// <summary>How the activity ended, or null while it is going on or when the plugin does not keep score.</summary>
    ActivityOutcome? Outcome(string state);
}

/// <summary>The plugins this device knows, by id. A message that names a plugin that is not here is shown with its words only.</summary>
public sealed class ActivityPlugins
{
    private readonly Dictionary<string, IActivityPlugin> _plugins = new(StringComparer.Ordinal);

    /// <summary>Adds a plugin (one with the same id is replaced).</summary>
    public void Register(IActivityPlugin plugin)
    {
        if (!new Activity(plugin.Id, 1, "").IsValid) throw new ArgumentException("That is not an id a plugin can have.", nameof(plugin));
        lock (_plugins) _plugins[plugin.Id] = plugin;
    }

    /// <summary>The plugin with an id, or null.</summary>
    public IActivityPlugin? Find(string id)
    {
        lock (_plugins) return _plugins.GetValueOrDefault(id);
    }

    /// <summary>All the plugins, by title.</summary>
    public IReadOnlyList<IActivityPlugin> All()
    {
        lock (_plugins) return _plugins.Values.OrderBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}

/// <summary>One move that counted: its message key, who made it (an account) and the move.</summary>
public sealed record ActivityStep(string Key, string Actor, string Move);

/// <summary>Where an activity has got to: the state, the moves that counted in order, and the key a next move should follow.</summary>
public sealed record ActivityGame(string State, IReadOnlyList<ActivityStep> Steps, string Head);

/// <summary>Where an activity is played: a room or a direct chat.</summary>
public interface IActivityHost
{
    /// <summary>Where the activity started by the message with this key has got to, or null when this device cannot play it.</summary>
    ActivityGame? GetActivity(string activityKey);

    /// <summary>Makes a move in the activity.</summary>
    Task<string> MoveAsync(string activityKey, string move);

    /// <summary>Your record against the other person in this chat for a plugin, or null where there is no one opponent (a room).</summary>
    ActivityRecord? GetRecord(string plugin);
}

/// <summary>
/// Works out where an activity is from its moves. Starting at the message that began it, the move that follows the current one is the one the plugin accepts; when several are
/// accepted (two people moved at once from the same place) the one with the lowest key wins, so every device picks the same, and the others are left out. A move the plugin
/// refuses, from someone who may not move, or one that follows nothing, never counts.
/// </summary>
internal sealed class ActivityTally
{
    /// <summary>The most moves that count; after this the activity is over whatever the plugin says.</summary>
    public const int MaxSteps = 1000;

    private sealed record Cached(string Parent, string Key, string StateAfter, HashSet<string> Candidates);

    private readonly List<Cached> _cache = new();
    private string? _beginState;
    private string _beginKey = "";

    /// <summary>
    /// Works the game out. Anything worked out before is reused as far as it still holds (a later move of the same game only has to be added), so a long game is not played again
    /// from the start each time it is looked at.
    /// </summary>
    /// <param name="plugin">The plugin the activity names.</param>
    /// <param name="key">The key of the message that started it.</param>
    /// <param name="init">What it needs to begin.</param>
    /// <param name="host">The account that started it.</param>
    /// <param name="moves">Every move filed under the activity: its key, the account that made it, and the move; any that name another activity are left out.</param>
    public ActivityGame? Build(IActivityPlugin plugin, string key, string init, string host, IEnumerable<(string Key, string Actor, ActivityMove Move)> moves)
    {
        if (_beginKey != key || _beginState == null && _cache.Count == 0)
        {
            _cache.Clear();
            _beginKey = key;
            _beginState = Safe(() => plugin.Begin(init, host));
        }
        if (_beginState == null) return null;

        var byParent = new Dictionary<string, List<(string Key, string Actor, string Move)>>(StringComparer.Ordinal);
        foreach (var (k, actor, move) in moves)
        {
            if (move.Target != key || k == key) continue;
            if (!byParent.TryGetValue(move.Parent, out var list)) byParent[move.Parent] = list = new();
            list.Add((k, actor, move.Move));
        }
        foreach (var list in byParent.Values) list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

        // What was worked out before holds as long as no move that was not there then now beats the one that was chosen, and the chosen one is still there.
        int keep = 0;
        string head = key;
        string state = _beginState;
        var steps = new List<ActivityStep>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { key };
        foreach (var c in _cache)
        {
            if (!byParent.TryGetValue(c.Parent, out var list) || !list.Any(m => m.Key == c.Key)) break;
            if (list.Any(m => string.CompareOrdinal(m.Key, c.Key) < 0 && !c.Candidates.Contains(m.Key))) break;
            var chosen = list.First(m => m.Key == c.Key);
            state = c.StateAfter;
            head = c.Key;
            steps.Add(new ActivityStep(chosen.Key, chosen.Actor, chosen.Move));
            visited.Add(c.Key);
            keep++;
        }
        if (keep < _cache.Count) _cache.RemoveRange(keep, _cache.Count - keep);

        while (steps.Count < MaxSteps && byParent.TryGetValue(head, out var candidates))
        {
            bool moved = false;
            foreach (var (k, actor, move) in candidates)
            {
                if (!visited.Add(k)) continue;
                var next = Safe(() => plugin.Apply(state, move, actor));
                if (next == null) continue;
                _cache.Add(new Cached(head, k, next, candidates.Select(c => c.Key).ToHashSet(StringComparer.Ordinal)));
                state = next;
                head = k;
                steps.Add(new ActivityStep(k, actor, move));
                moved = true;
                break;
            }
            if (!moved) break;
        }
        return new ActivityGame(state, steps, head);
    }

    // A plugin that fails (a mistake in it, or it ran out of time or memory) refuses, as if it had said no.
    private static string? Safe(Func<string?> run)
    {
        try { return run(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}
