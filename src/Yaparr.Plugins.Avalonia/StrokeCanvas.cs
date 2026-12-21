using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Media;
using Avalonia.VisualTree;
using Yaparr.Chat;

namespace Yaparr.Plugins.Avalonia;

/// <summary>
/// A page that can be drawn on (see <see cref="ActivityCanvas"/>): it draws the strokes it is given and turns a finger or mouse drag into a new stroke, which it reports as text the
/// plugin understands (<see cref="StrokeDrawn"/>): the points, four characters each, x and y as two base 36 digits in the plugin's units. A long drag is cut into strokes of a few
/// dozen points that follow on from each other. It knows nothing about colours or turns; the plugin says what a stroke means.
/// </summary>
public sealed class StrokeCanvas : Control
{
    private const int MaxPointsPerStroke = 40;
    private const double MinStep = 2.5;
    private const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";

    private readonly ActivityCanvas _canvas;
    private readonly List<Point> _drawing = new();
    private readonly IBrush _ink;
    private bool _down;
    private readonly List<(InputElement Owner, GestureRecognizer Recognizer)> _held = new();

    public StrokeCanvas(ActivityCanvas canvas, double width)
    {
        _canvas = canvas;
        Width = width;
        Height = Math.Round(width * canvas.Height / canvas.Width);
        _ink = Brush.Parse(canvas.InkColor);
        Cursor = new Cursor(StandardCursorType.Cross);
        ClipToBounds = true;
    }

    /// <summary>A stroke was drawn: its points, encoded.</summary>
    public event Action<string>? StrokeDrawn;

    private double Scale => Bounds.Width <= 0 ? 1 : Bounds.Width / _canvas.Width;

    public override void Render(DrawingContext context)
    {
        var scale = Scale;
        context.DrawRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.Parse("#9AA0A6")), 1), new Rect(0, 0, Bounds.Width, Bounds.Height), 4, 4);
        foreach (var stroke in _canvas.Strokes) Draw(context, Brush.Parse(stroke.Color), stroke.Width * scale, stroke.Points.Select((v, i) => v * scale).ToList());
        if (_drawing.Count > 0) Draw(context, _ink, _canvas.InkWidth * scale, _drawing.SelectMany(p => new[] { p.X, p.Y }).ToList());
    }

    private static void Draw(DrawingContext context, IBrush brush, double width, IReadOnlyList<double> points)
    {
        int n = points.Count / 2;
        if (n == 0) return;
        if (n == 1)
        {
            context.DrawEllipse(brush, null, new Point(points[0], points[1]), width / 2, width / 2);
            return;
        }
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(points[0], points[1]), false);
            for (int i = 1; i < n; i++) g.LineTo(new Point(points[i * 2], points[i * 2 + 1]));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(brush, width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(this);
        e.Handled = true;
        _down = true;
        HoldBackScrolling();
        _drawing.Clear();
        _drawing.Add(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_down) return;
        e.Handled = true;
        var p = e.GetPosition(this);
        var last = _drawing[^1];
        if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) < MinStep) return;
        _drawing.Add(p);
        if (_drawing.Count >= MaxPointsPerStroke) Flush(keepLast: true);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_down) return;
        e.Handled = true;
        _down = false;
        ReleaseScrolling();
        e.Pointer.Capture(null);
        Flush(keepLast: false);
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_down) return;
        _down = false;
        ReleaseScrolling();
        Flush(keepLast: false);
        InvalidateVisual();
    }

    // A drag on a phone would otherwise scroll the list of messages this page sits in: while the finger is down, what is above takes no part in touch scrolling.
    private void HoldBackScrolling()
    {
        foreach (var owner in this.GetVisualAncestors().OfType<InputElement>())
            foreach (var recognizer in owner.GestureRecognizers.ToList())
            {
                owner.GestureRecognizers.Remove(recognizer);
                _held.Add((owner, recognizer));
            }
    }

    private void ReleaseScrolling()
    {
        foreach (var (owner, recognizer) in _held) owner.GestureRecognizers.Add(recognizer);
        _held.Clear();
    }

    private void Flush(bool keepLast)
    {
        if (_drawing.Count == 0) return;
        var scale = Scale;
        var text = string.Concat(_drawing.Select(p => Encode(p.X / scale, _canvas.Width) + Encode(p.Y / scale, _canvas.Height)));
        var last = _drawing[^1];
        _drawing.Clear();
        if (keepLast) _drawing.Add(last);
        StrokeDrawn?.Invoke(text);
    }

    private static string Encode(double value, int max)
    {
        int v = (int)Math.Round(Math.Clamp(value, 0, max));
        return new string(new[] { Digits[v / 36], Digits[v % 36] });
    }
}
