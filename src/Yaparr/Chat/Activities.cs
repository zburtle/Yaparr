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

    /// <summary>A drawing area to draw on, in place of (or as well as) the grid of cells; null for none.</summary>
    public ActivityCanvas? Canvas { get; init; }
}

/// <summary>
/// A page to draw on. Its size is in the plugin's own units (a stroke's points are in them too); the app scales it to fit. A stroke the person draws is told to the plugin as a cell
/// called <c>stroke:</c> and its points (each two characters for x and two for y, in base 36, scaled to <see cref="Width"/> by <see cref="Height"/>).
/// </summary>
/// <param name="Items">What is on the page so far (strokes, words and pictures), oldest first; the later ones are drawn over the earlier.</param>
/// <param name="InkColor">The colour a stroke the person is drawing now shows in, as #rrggbb.</param>
/// <param name="InkWidth">How wide it is, in the plugin's units.</param>
public sealed record ActivityCanvas(int Width, int Height, IReadOnlyList<ActivityItem> Items, string InkColor, double InkWidth)
{
    /// <summary>Just the strokes of <see cref="Items"/>.</summary>
    public IEnumerable<ActivityStroke> Strokes => Items.OfType<ActivityStroke>();

    /// <summary>True while a drag moves words and pictures (see <see cref="ActivityText.Ref"/>) instead of drawing a stroke.</summary>
    public bool Moving { get; init; }
}

/// <summary>Something on an <see cref="ActivityCanvas"/>: an <see cref="ActivityStroke"/>, <see cref="ActivityText"/> or <see cref="ActivityPicture"/>.</summary>
public abstract record ActivityItem;

/// <summary>A line drawn on an <see cref="ActivityCanvas"/>: its colour (#rrggbb), how wide it is, and its points as x, y, x, y ...</summary>
public sealed record ActivityStroke(string Color, double Width, IReadOnlyList<double> Points) : ActivityItem;

/// <summary>Words on a canvas: their colour (#rrggbb), the height of a line in the canvas's units, and where the top left corner is.</summary>
public sealed record ActivityText(string Color, double Size, double X, double Y, string Text) : ActivityItem
{
    /// <summary>The plugin's number for this item, which it is told when the item is moved (<c>move:ref:x:y</c>); negative when it cannot be moved.</summary>
    public int Ref { get; init; } = -1;
}

/// <summary>
/// A picture on a canvas: the file is found by its hash (<see cref="Attachment.HashOf"/>), <paramref name="Bytes"/> long, and is fetched from the people in the chat when this device
/// does not have it. Where the top left corner is and how wide it is show in the canvas's units; the height follows from the picture.
/// </summary>
public sealed record ActivityPicture(string Hash, long Bytes, double X, double Y, double Width) : ActivityItem
{
    /// <summary>As for <see cref="ActivityText.Ref"/>.</summary>
    public int Ref { get; init; } = -1;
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
/// <summary>A button under the board. A <c>Color</c> (#rrggbb) makes it a round swatch of that colour (the text is then its name, for a screen reader); <c>Active</c> marks the one that is chosen.</summary>
public sealed record ActivityButton(string Id, string Text)
{
    public string Color { get; init; } = "";
    public bool Active { get; init; }
    /// <summary>A picture in place of the words (the words stay as its name for a screen reader): <c>eraser</c>, <c>text</c>, <c>image</c>, <c>undo</c>, <c>trash</c>, or <c>pen1</c> to <c>pen4</c> (a line as thick as the pen). Anything else shows the words.</summary>
    public string Icon { get; init; } = "";
    /// <summary>Buttons with the same group are laid out together in one row, spread evenly across the width.</summary>
    public string Group { get; init; } = "";
}

/// <summary>What a tap does: the cells that are chosen now (kept on this device only), and a move to make when the taps added up to one, or what to begin a new activity of the same plugin with (a rematch; the one who tapped starts it).</summary>
public sealed record ActivityTap(IReadOnlyList<string> Selection, string? Move, string? Start = null);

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

    /// <summary>
    /// Whether everyone may add to it at the same time, in any room or chat (a whiteboard), rather than taking turns (a game). A shared activity has no chain of moves: every move that the plugin
    /// accepts counts, in the order of their times, and is offered in rooms as well as in direct chats.
    /// </summary>
    bool Shared { get; }

    /// <summary>Whether the plugin says how an activity ended (<see cref="Outcome"/>), so that a record can be kept.</summary>
    bool KeepsScore { get; }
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

/// <summary>The newest activity of a plugin in a chat: the key of its message, and whether it is over (a finished game; a whiteboard never is).</summary>
public sealed record ActivityRef(string Key, bool Over);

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

    private readonly List<string> _sharedSeen = new();
    private readonly List<ActivityStep> _sharedSteps = new();
    private string? _sharedState;

    /// <summary>
    /// The same for a shared activity (<see cref="IActivityPlugin.Shared"/>): there is no chain. Every move filed under it is tried in the order of its time (then its key, so every device
    /// has the same order), and those the plugin accepts count. What was worked out before is reused while the moves seen so far are still the first ones in the order.
    /// </summary>
    public ActivityGame? BuildShared(IActivityPlugin plugin, string key, string init, string host, IEnumerable<(string Key, string Actor, long Ts, ActivityMove Move)> moves)
    {
        var ordered = moves.Where(m => m.Move.Target == key && m.Key != key)
            .OrderBy(m => m.Ts).ThenBy(m => m.Key, StringComparer.Ordinal).Take(MaxShared).ToList();
        if (_beginKey != key || _sharedState == null || _sharedSeen.Count > ordered.Count || !ordered.Take(_sharedSeen.Count).Select(m => m.Key).SequenceEqual(_sharedSeen))
        {
            _sharedSeen.Clear();
            _sharedSteps.Clear();
            _beginKey = key;
            _sharedState = Safe(() => plugin.Begin(init, host));
        }
        if (_sharedState == null) return null;
        for (int i = _sharedSeen.Count; i < ordered.Count; i++)
        {
            var (k, actor, _, move) = ordered[i];
            var next = Safe(() => plugin.Apply(_sharedState, move.Move, actor));
            _sharedSeen.Add(k);
            if (next == null) continue;
            _sharedState = next;
            _sharedSteps.Add(new ActivityStep(k, actor, move.Move));
        }
        return new ActivityGame(_sharedState, _sharedSteps.ToList(), key);
    }

    /// <summary>The most moves of a shared activity that count.</summary>
    public const int MaxShared = 6000;

    // A plugin that fails (a mistake in it, or it ran out of time or memory) refuses, as if it had said no.
    private static string? Safe(Func<string?> run)
    {
        try { return run(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}
