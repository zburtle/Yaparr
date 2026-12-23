using System.Text.Json;
using Jint;
using Yaparr.Chat;

namespace Yaparr.Plugins;

/// <summary>
/// A plugin written in JavaScript, run in a sandbox: a Jint interpreter (no native code, so it behaves the same on every platform the app runs on) that has nothing but the language
/// itself. There is no way in it to reach the file system, the network, the clock or the app: .NET types are not exposed to it, and the script cannot import anything. What it can
/// use is capped: one call may run for <see cref="TimeLimit"/>, take <see cref="MemoryLimit"/> bytes and run <see cref="MaxStatements"/> statements, and a script that goes past
/// any of them is stopped and its call counts as a refusal. After any failure the interpreter is thrown away and made again from the script, so one bad call cannot leave
/// anything behind for the next.
///
/// The script defines <c>Id</c>, <c>Title</c> and the functions <c>startWords(init, by)</c>, <c>begin(init, host)</c>, <c>apply(state, move, actor)</c>,
/// <c>view(state, selection, viewer)</c> and <c>tap(state, selection, cell, viewer)</c>, which take and give text (the state, the selection and what is drawn are JSON); see
/// <c>docs/plugins.md</c>. It must give the same answer to the same arguments on every device, so it has no randomness and no clock.
/// </summary>
public sealed class ScriptActivityPlugin : IActivityPlugin
{
    /// <summary>The longest one call may run.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(3);

    /// <summary>The most memory the interpreter may hold.</summary>
    public const long MemoryLimit = 64L * 1024 * 1024;

    /// <summary>The most statements one call may run.</summary>
    public const int MaxStatements = 20_000_000;

    /// <summary>The longest text a script may give back (a state is also carried around and kept, so it must stay small).</summary>
    public const int MaxResult = 8 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly string _script;
    private readonly object _gate = new();
    private Engine? _engine;

    /// <summary>Loads a script. It is run once to read its id and title; it throws when it does not define them or cannot be run.</summary>
    public ScriptActivityPlugin(string script)
    {
        _script = script;
        _engine = Create(script);
        Id = _engine.GetValue("Id").AsString();
        Title = _engine.GetValue("Title").AsString();
        var sharedFlag = _engine.GetValue("Shared");
        Shared = sharedFlag.IsBoolean() && sharedFlag.AsBoolean();
    }

    public string Id { get; }

    public string Title { get; }

    public bool Shared { get; }

    public bool KeepsScore => DefinesOutcome;

    /// <summary>The scripts that come with the app: the text of the one called <paramref name="name"/> (<c>chess</c>).</summary>
    public static string BuiltInScript(string name)
    {
        using var stream = typeof(ScriptActivityPlugin).Assembly.GetManifestResourceStream("Yaparr.Plugins.Scripts." + name + ".js")
            ?? throw new ArgumentException("There is no plugin called " + name + ".", nameof(name));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The chess plugin that comes with the app.</summary>
    public static ScriptActivityPlugin Chess() => new(BuiltInScript("chess"));

    /// <summary>The whiteboard plugin that comes with the app.</summary>
    public static ScriptActivityPlugin Whiteboard() => new(BuiltInScript("whiteboard"));

    /// <summary>The Scrabble plugin that comes with the app.</summary>
    public static ScriptActivityPlugin Scrabble() => new(BuiltInScript("scrabble"));

    /// <summary>A new interpreter with the script loaded and the limits on. Nothing from .NET is given to it (see the class remarks).</summary>
    public static Engine Create(string script)
    {
        var engine = new Engine(options => options
            .Strict()
            .TimeoutInterval(TimeLimit)
            .LimitMemory(MemoryLimit)
            .LimitRecursion(256)
            .MaxStatements(MaxStatements));
        engine.Execute(script);
        return engine;
    }

    public string Words(string init, string startedBy) => Call("startWords", init, startedBy) ?? Title;

    public string? Begin(string init, string host) => Call("begin", init, host);

    public string? Apply(string state, string move, string actor) => Call("apply", state, move, actor);

    public ActivityView View(string state, IReadOnlyList<string> selection, string viewer)
    {
        var json = Call("view", state, JsonSerializer.Serialize(selection), viewer) ?? throw new InvalidOperationException("The plugin drew nothing.");
        var drawn = JsonSerializer.Deserialize<DrawnView>(json, Json) ?? throw new InvalidOperationException("The plugin drew nothing.");
        var cells = (drawn.Cells ?? new()).Take(MaxCells).Select(c => new ActivityCell(c.Id ?? "", c.Text ?? "", c.Shade ?? "light", c.Selected, c.Tappable, c.Ink ?? "")).ToList();
        var buttons = (drawn.Buttons ?? new()).Take(12).Select(b => new ActivityButton(b.Id ?? "", b.Text ?? "") { Color = string.IsNullOrEmpty(b.Color) ? "" : Colour(b.Color), Active = b.Active, Icon = Word(b.Icon), Group = Word(b.Group) }).ToList();
        return new ActivityView(Clip(drawn.Status ?? "", 200), drawn.Over, Math.Clamp(drawn.Columns, 1, 16), cells, buttons) { Canvas = ReadCanvas(drawn.Canvas) };
    }

    public ActivityTap Tap(string state, IReadOnlyList<string> selection, string cell, string viewer)
    {
        var json = Call("tap", state, JsonSerializer.Serialize(selection), cell, viewer) ?? throw new InvalidOperationException("The plugin did not answer.");
        var tapped = JsonSerializer.Deserialize<Tapped>(json, Json) ?? throw new InvalidOperationException("The plugin did not answer.");
        return new ActivityTap((tapped.Selection ?? new()).Take(MaxSelection).ToList(), tapped.Move is { } m && ActivityMove.IsAcceptable(m) ? m : null,
            tapped.Start is { } s && new Activity(Id, 1, s).IsValid ? s : null);
    }

    public ActivityOutcome? Outcome(string state)
    {
        if (!DefinesOutcome) return null;
        var json = Call("outcome", state);
        if (json == null) return null;
        var o = JsonSerializer.Deserialize<DrawnOutcome>(json, Json);
        if (o is not { Over: true, Players: { Count: 2 } } || o.Players.Any(string.IsNullOrEmpty)) return null;
        return new ActivityOutcome(o.Players!, o.Winner is { Length: > 0 } w && o.Players.Contains(w) ? w : null);
    }

    // Only a plugin that keeps score has an outcome function.
    private bool DefinesOutcome
    {
        get
        {
            lock (_gate)
            {
                _engine ??= Create(_script);
                return !_engine.GetValue("outcome").IsUndefined();
            }
        }
    }

    private sealed class DrawnOutcome
    {
        public bool Over { get; set; }
        public List<string?>? Players { get; set; }
        public string? Winner { get; set; }
    }

    private const int MaxItems = 6000, MaxPoints = 100, MaxWords = 200;

    private static ActivityCanvas? ReadCanvas(DrawnCanvas? c)
    {
        if (c == null) return null;
        var items = new List<ActivityItem>();
        foreach (var i in (c.Items ?? new()).Take(MaxItems))
        {
            switch (i.K)
            {
                case "s" when (i.P?.Count ?? 0) >= 2:
                    items.Add(new ActivityStroke(Colour(i.C), Math.Clamp(i.W, 0.5, 64), i.P!.Take(MaxPoints * 2 & ~1).ToList()));
                    break;
                case "t" when !string.IsNullOrWhiteSpace(i.T):
                    items.Add(new ActivityText(Colour(i.C), Math.Clamp(i.Z, 6, 400), Math.Clamp(i.X, 0, 4000), Math.Clamp(i.Y, 0, 4000), Clip(i.T!, MaxWords)) { Ref = i.R });
                    break;
                case "i" when i.H is { Length: 64 } hash && hash.All(Uri.IsHexDigit) && i.S is >= 1 and <= Attachment.MaxBytes:
                    items.Add(new ActivityPicture(hash.ToLowerInvariant(), i.S, Math.Clamp(i.X, 0, 4000), Math.Clamp(i.Y, 0, 4000), Math.Clamp(i.W, 10, 4000)) { Ref = i.R });
                    break;
            }
        }
        return new ActivityCanvas(Math.Clamp(c.Width, 100, 4000), Math.Clamp(c.Height, 100, 4000), items, Colour(c.InkColor), Math.Clamp(c.InkWidth, 0.5, 64)) { Moving = c.Moving };
    }

    // A colour from a plugin is #rrggbb or it is black: nothing else is passed to the screen.
    // A short plain name (an icon, a group): letters and digits only.
    private static string Word(string? text) => text is { Length: > 0 and <= 12 } && text.All(char.IsAsciiLetterOrDigit) ? text : "";

    private static string Colour(string? text) => text is { Length: 7 } && text[0] == '#' && text.Skip(1).All(Uri.IsHexDigit) ? text : "#000000";

    private sealed class DrawnCanvas
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public string? InkColor { get; set; }
        public double InkWidth { get; set; }
        public bool Moving { get; set; }
        public List<DrawnItem>? Items { get; set; }
    }

    // One thing on the page; K says which kind (s, t or i) and so which of the others are used.
    private sealed class DrawnItem
    {
        public string? K { get; set; }
        public string? C { get; set; }      // colour
        public double W { get; set; }       // a stroke's width, or a picture's
        public List<double>? P { get; set; }// a stroke's points
        public double Z { get; set; }       // the size of words
        public double X { get; set; }
        public double Y { get; set; }
        public string? T { get; set; }      // words
        public string? H { get; set; }      // a picture's hash
        public long S { get; set; }         // and its length
        public int R { get; set; } = -1;    // the number the plugin knows it by, for moving it
    }

    private const int MaxCells = 256;
    private const int MaxSelection = 40;

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];

    // Calls a function of the script with text and gives back its text, or null when it gave nothing (null or undefined). One call at a time: the interpreter is not thread safe.
    private string? Call(string function, params string[] arguments)
    {
        lock (_gate)
        {
            _engine ??= Create(_script);
            try
            {
                var result = _engine.Invoke(function, arguments.Cast<object>().ToArray());
                if (result.IsNull() || result.IsUndefined()) return null;
                var text = result.AsString();
                if (text.Length > MaxResult) throw new InvalidOperationException("The plugin gave back too much.");
                return text;
            }
            catch
            {
                // Whatever went wrong (a mistake in the script, the time or memory ran out), start again from the script next time.
                _engine = null;
                throw;
            }
        }
    }

    private sealed class DrawnView
    {
        public string? Status { get; set; }
        public bool Over { get; set; }
        public int Columns { get; set; }
        public List<DrawnCell>? Cells { get; set; }
        public List<DrawnButton>? Buttons { get; set; }
        public DrawnCanvas? Canvas { get; set; }
    }

    private sealed class DrawnCell
    {
        public string? Id { get; set; }
        public string? Text { get; set; }
        public string? Shade { get; set; }
        public string? Ink { get; set; }
        public bool Selected { get; set; }
        public bool Tappable { get; set; }
    }

    private sealed class DrawnButton
    {
        public string? Id { get; set; }
        public string? Text { get; set; }
        public string? Color { get; set; }
        public bool Active { get; set; }
        public string? Icon { get; set; }
        public string? Group { get; set; }
    }

    private sealed class Tapped
    {
        public List<string>? Selection { get; set; }
        public string? Move { get; set; }
        public string? Start { get; set; }  // a new activity to begin, with this to begin it with (a rematch)
    }
}
