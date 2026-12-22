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
/// dozen points that follow on from each other. It also draws the words and pictures on the page. When it is told to <see cref="Placing"/> something, a tap puts it where the tap was
/// (<see cref="Placed"/>) instead of starting a stroke. It knows nothing about colours or turns; the plugin says what a stroke means.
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

    private readonly Dictionary<string, AttachmentState> _pictures = new();
    private readonly List<(Rect Area, ActivityPicture Picture)> _placeholders = new();

    public StrokeCanvas(ActivityCanvas canvas, double width, string? placing = null)
    {
        _canvas = canvas;
        Placing = placing;
        Width = width;
        Height = Math.Round(width * canvas.Height / canvas.Width);
        _ink = Brush.Parse(canvas.InkColor);
        Cursor = new Cursor(placing == null ? StandardCursorType.Cross : StandardCursorType.Hand);
        ClipToBounds = true;
    }

    /// <summary>A stroke was drawn: its points, encoded.</summary>
    public event Action<string>? StrokeDrawn;

    /// <summary>What the next tap puts on the page, in words for the person ("Tap where the words go"), or null when a tap starts a stroke.</summary>
    public string? Placing { get; }

    /// <summary>A tap while <see cref="Placing"/>: where, in the plugin's units.</summary>
    public event Action<int, int>? Placed;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActivityPictures.Arrived += PictureArrived;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActivityPictures.Arrived -= PictureArrived;
        base.OnDetachedFromVisualTree(e);
    }

    private void PictureArrived(string hash) => global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        foreach (var key in _pictures.Where(p => p.Key == hash).Select(p => p.Key).ToList()) _pictures.Remove(key);
        InvalidateVisual();
    });

    // Asks the app for a picture this device does not have (once for each, until it has been fetched), and draws again when it has been told how that went.
    private async void WantPicture(ActivityPicture picture, bool force)
    {
        _pictures[picture.Hash] = AttachmentState.Fetching;
        var state = AttachmentState.Unavailable;
        await Task.Yield();     // this may be called while drawing, and nothing may be invalidated then
        try { if (ActivityPictures.Fetcher is { } fetch) state = await fetch(picture.Hash, picture.Bytes, force); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _pictures[picture.Hash] = state;
        InvalidateVisual();
    }

    private double Scale => Bounds.Width <= 0 ? 1 : Bounds.Width / _canvas.Width;

    public override void Render(DrawingContext context)
    {
        var scale = Scale;
        context.DrawRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.Parse("#9AA0A6")), 1), new Rect(0, 0, Bounds.Width, Bounds.Height), 4, 4);
        _placeholders.Clear();
        foreach (var item in _canvas.Items)
        {
            switch (item)
            {
                case ActivityStroke stroke:
                    Draw(context, Brush.Parse(stroke.Color), stroke.Width * scale, stroke.Points.Select(v => v * scale).ToList());
                    break;
                case ActivityText text:
                    var formatted = new FormattedText(text.Text, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, text.Size * scale, Brush.Parse(text.Color))
                    {
                        MaxTextWidth = Math.Max(20, Bounds.Width - text.X * scale), MaxTextHeight = Math.Max(20, Bounds.Height - text.Y * scale),
                    };
                    context.DrawText(formatted, new Point(text.X * scale, text.Y * scale));
                    break;
                case ActivityPicture picture:
                    DrawPicture(context, picture, scale);
                    break;
            }
        }
        if (_drawing.Count > 0) Draw(context, _ink, _canvas.InkWidth * scale, _drawing.SelectMany(p => new[] { p.X, p.Y }).ToList());
        if (Placing != null)
        {
            var banner = new FormattedText(Placing, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 14, Brushes.White) { MaxTextWidth = Math.Max(40, Bounds.Width - 32) };
            var box = new Rect(8, 8, banner.Width + 20, banner.Height + 12);
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(0xE0, 0x20, 0x24, 0x2C)), null, box, 10, 10);
            context.DrawText(banner, new Point(18, 14));
        }
    }

    private void DrawPicture(DrawingContext context, ActivityPicture picture, double scale)
    {
        var width = picture.Width * scale;
        var look = ActivityPictures.Get(picture.Hash);
        if (look != null)
        {
            var area = new Rect(picture.X * scale, picture.Y * scale, width, width * look.Height / look.Width);
            context.DrawImage(look.Image, new Rect(0, 0, look.Image.PixelSize.Width, look.Image.PixelSize.Height), area);
            return;
        }
        if (!_pictures.TryGetValue(picture.Hash, out var state)) { WantPicture(picture, force: false); state = AttachmentState.Fetching; }
        var box = new Rect(picture.X * scale, picture.Y * scale, width, width * 0.75);
        _placeholders.Add((box, picture));
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80)), new Pen(new SolidColorBrush(Color.Parse("#9AA0A6")), 1, DashStyle.Dash), box, 4, 4);
        var words = state switch
        {
            AttachmentState.Fetching => "Loading the picture\u2026",
            AttachmentState.NeedsConfirmation => "Tap to load the picture",
            _ => "The picture is not here. Tap to try again",
        };
        var note = new FormattedText(words, System.Globalization.CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 13, new SolidColorBrush(Color.Parse("#5F6368")))
        {
            MaxTextWidth = Math.Max(20, box.Width - 12), TextAlignment = TextAlignment.Center,
        };
        context.DrawText(note, new Point(box.X + 6, box.Y + Math.Max(4, (box.Height - note.Height) / 2)));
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
        var at = e.GetPosition(this);
        // A tap on a picture that has not come: try again, asking for it even if it is big or from someone not known.
        if (_placeholders.FirstOrDefault(p => p.Area.Contains(at)) is { Picture: { } waiting } && _pictures.TryGetValue(waiting.Hash, out var seen) && seen != AttachmentState.Fetching)
        {
            e.Handled = true;
            WantPicture(waiting, force: true);
            InvalidateVisual();
            return;
        }
        if (Placing != null)
        {
            e.Handled = true;
            var s = Scale;
            Placed?.Invoke((int)Math.Round(Math.Clamp(at.X / s, 0, _canvas.Width)), (int)Math.Round(Math.Clamp(at.Y / s, 0, _canvas.Height)));
            return;
        }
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
