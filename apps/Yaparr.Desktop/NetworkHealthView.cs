using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yaparr.Chat;
using Yaparr.Identity;
using Yaparr.Voice;

namespace Yaparr.Desktop;

/// <summary>
/// "Why can't I hear them?": one row for each person connected (how they are reached, a plain-language diagnosis and a button for the fix),
/// and for each room a small graph of who is connected to whom, with a warning when the room has split. Shown under the connection check in
/// the settings under Network and kept up to date every few seconds while it is showing.
/// </summary>
public sealed class NetworkHealthView : UserControl
{
    private readonly StackPanel _people = new() { Spacing = 8 };
    private readonly StackPanel _rooms = new() { Spacing = 10 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private Func<ChatNode?> _node = () => null;
    private Func<VoiceSession?> _voice = () => null;
    private Action<string> _openSettings = _ => { };

    public NetworkHealthView()
    {
        var root = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        root.Children.Add(new TextBlock { Text = "People you are connected to", FontWeight = FontWeight.SemiBold });
        root.Children.Add(_people);
        root.Children.Add(_rooms);
        Content = root;
        _timer.Tick += (_, _) => Refresh();
    }

    internal void Attach(Func<ChatNode?> node, Func<VoiceSession?> voice, Action<string> openSettings)
        => (_node, _voice, _openSettings) = (node, voice, openSettings);

    /// <summary>Called as the section is shown or hidden: it only looks while it is on screen.</summary>
    internal void SetActive(bool on)
    {
        if (on) { Refresh(); _timer.Start(); }
        else _timer.Stop();
    }

    private static IBrush LevelBrush(CheckLevel level) => Brush(level switch { CheckLevel.Ok => "Good", CheckLevel.Info => "Muted", CheckLevel.Warning => "Warn", _ => "Bad" });

    private static IBrush Brush(string key) =>
        Application.Current?.TryFindResource(key, Application.Current.ActualThemeVariant, out var r) == true && r is IBrush b ? b : Brushes.Gray;

    private static string LevelGlyph(CheckLevel level) => level switch { CheckLevel.Ok => "✓", CheckLevel.Info => "•", CheckLevel.Warning => "!", _ => "✕" };

    internal void Refresh()
    {
        _people.Children.Clear();
        _rooms.Children.Clear();
        if (_node() is not { } node) { _people.Children.Add(Muted("Not started yet.")); return; }

        var voice = _voice();
        var health = node.GetNetworkHealth(id => voice != null && voice.HeardFrom.Contains(id) && voice.Quality(id) is { Received: > 0 } q ? q.LossRate : null);
        if (health.Count == 0) _people.Children.Add(Muted("Nobody is connected right now."));
        foreach (var (h, d) in health.OrderByDescending(x => x.Diagnosis.Level).ThenBy(x => x.Health.Name, StringComparer.CurrentCultureIgnoreCase))
            _people.Children.Add(Row(h, d));

        foreach (var room in node.Rooms)
            if (node.GetRoomGraph(room.RoomId) is { Nodes.Count: > 1 } graph) _rooms.Children.Add(RoomView(room.Name, graph));
    }

    private static TextBlock Muted(string text) => new() { Text = text, Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap };

    private Control Row(PeerHealth h, HealthDiagnosis d)
    {
        var text = new StackPanel { Spacing = 2 };
        var title = h.Name + (h.RelaysForOthers == true ? "  ·  relays for others" : "");
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = d.Text, Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap });
        if (h.RttMs is { } rtt) text.Children.Add(new TextBlock { Text = $"Round trip {rtt:0} ms", Foreground = Brush("Muted"), FontSize = 12 });
        if (FixButton(h, d.Fix) is { } fix) text.Children.Add(fix);
        var row = new DockPanel { LastChildFill = true };
        var glyph = new TextBlock { Text = LevelGlyph(d.Level), Foreground = LevelBrush(d.Level), FontWeight = FontWeight.Bold, FontSize = 15, Width = 22 };
        DockPanel.SetDock(glyph, Dock.Left);
        row.Children.Add(glyph);
        row.Children.Add(text);
        AutomationProperties(row, $"{h.Name}: {d.Text}");
        return row;
    }

    private static void AutomationProperties(Control c, string name) => Avalonia.Automation.AutomationProperties.SetName(c, name);

    private Control? FixButton(PeerHealth h, HealthFix fix)
    {
        if (fix == HealthFix.RelayViaMember && h.RelayOptions is { Count: > 0 } options) return RelayButton(h, options[0]);
        var (label, section) = fix switch
        {
            HealthFix.SetUpTurn => ("Set up a TURN relay…", "turn"),
            HealthFix.EnableTurn => ("Turn on the TURN relay…", "turn"),
            _ => (null, null),
        };
        if (label == null) return null;
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        button.Click += (_, _) => _openSettings(section!);
        return button;
    }

    // Asks for a path through a member now, and says how it went in place of the button (the list is rebuilt every few seconds, so the answer is kept by the person).
    private Control RelayButton(PeerHealth h, RelayOption via)
    {
        var button = new Button { Content = $"Ask {via.Name} to relay", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        var panel = new StackPanel { Spacing = 2 };
        var status = new TextBlock { Foreground = Brush("Muted"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        panel.Children.Add(button);
        panel.Children.Add(status);
        button.Click += async (_, _) =>
        {
            if (_node() is not { } node) return;
            button.IsEnabled = false;
            status.IsVisible = true;
            status.Text = "Trying…";
            try { status.Text = RelayRequestText.Describe(await node.RequestRelayAsync(h.Id, via.Id), via.Name); }
            catch (OperationCanceledException) { status.Text = "Cancelled."; }
            finally { button.IsEnabled = true; }
        };
        return panel;
    }

    private Control RoomView(string name, RoomGraph graph)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = "Room: " + name, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        var summary = new TextBlock { Text = graph.Describe(), TextWrapping = TextWrapping.Wrap, Foreground = graph.IsSplit ? Brush("Warn") : Brush("Muted") };
        panel.Children.Add(summary);
        panel.Children.Add(Draw(graph));
        return panel;
    }

    // The members on a circle, this device at the top; a line for each connection. Members cut off from us are drawn in the warning colour.
    private static Control Draw(RoomGraph graph)
    {
        const double W = 360, H = 240, R = 14;
        var canvas = new Canvas { Width = W, Height = H, HorizontalAlignment = HorizontalAlignment.Left };
        var order = graph.Nodes.OrderByDescending(n => n.IsSelf).ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var groups = graph.Groups;
        var withUs = groups.Count > 0 ? groups[0].Select(n => n.Id).ToHashSet() : new HashSet<PeerId>();
        var at = new Dictionary<PeerId, Point>();
        for (int i = 0; i < order.Count; i++)
        {
            double angle = -Math.PI / 2 + 2 * Math.PI * i / order.Count;
            at[order[i].Id] = order.Count == 1 ? new Point(W / 2, H / 2) : new Point(W / 2 + (W / 2 - 60) * Math.Cos(angle), H / 2 + (H / 2 - 32) * Math.Sin(angle));
        }
        foreach (var e in graph.Edges)
            if (at.TryGetValue(e.A, out var a) && at.TryGetValue(e.B, out var b))
                canvas.Children.Add(new Line { StartPoint = a, EndPoint = b, Stroke = Brush("Muted"), StrokeThickness = 1.5 });
        foreach (var n in order)
        {
            var p = at[n.Id];
            var dot = new Ellipse { Width = R * 2, Height = R * 2, Fill = n.IsSelf ? Brush("Accent") : withUs.Contains(n.Id) ? Brush("Good") : Brush("Warn") };
            Canvas.SetLeft(dot, p.X - R); Canvas.SetTop(dot, p.Y - R);
            canvas.Children.Add(dot);
            var label = new TextBlock { Text = n.Name, FontSize = 12, MaxWidth = 110, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center };
            label.Measure(Size.Infinity);
            Canvas.SetLeft(label, Math.Clamp(p.X - label.DesiredSize.Width / 2, 0, W - label.DesiredSize.Width)); Canvas.SetTop(label, p.Y + R + 1);
            canvas.Children.Add(label);
        }
        Avalonia.Automation.AutomationProperties.SetName(canvas, graph.Describe());
        return canvas;
    }
}
