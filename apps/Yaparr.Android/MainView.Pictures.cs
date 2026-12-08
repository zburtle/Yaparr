using Avalonia;
using Avalonia.Input;
using Avalonia.Media;

namespace Yaparr.AndroidApp;

// A picture, big, as on the computer: two fingers pinch to zoom (up to 8 times), one finger drags a zoomed picture around, a double tap zooms in and out,
// and a swipe left or right on a picture that is not zoomed goes to the next or previous picture of the chat (of the channel on show).
public partial class MainView
{
    private const double MaxPictureZoom = 8;
    private const double SwipeAfter = 70;

    private double _zoom = 1;
    private Vector _pan;
    private readonly Dictionary<long, Point> _fingers = new();
    private double _pinchDistance, _pinchZoom;
    private Point _pinchMiddle;
    private Point? _swipeFrom;

    /// <summary>The pictures of the chat that are on this phone, in the order of the messages.</summary>
    internal static List<Line> PicturesOf(IEnumerable<Line> lines) => lines.Where(l => !l.IsMarker && l.HasPicture).ToList();

    /// <summary>"3 of 7" over the picture, empty when it is the only one.</summary>
    internal static string PictureCountText(int index, int count) => count > 1 && index >= 0 ? $"{index + 1} of {count}" : "";

    /// <summary>
    /// The new pan after zooming by <paramref name="factor"/> about <paramref name="at"/> (a point of the host), so that what is under the fingers stays there;
    /// and the zoom, held between 1 and <see cref="MaxPictureZoom"/>.
    /// </summary>
    internal static (double Zoom, Vector Pan) ZoomAt(double zoom, Vector pan, Point at, double factor)
    {
        double next = Math.Clamp(zoom * factor, 1, MaxPictureZoom);
        if (next <= 1.0001) return (1, default);
        double f = next / zoom;
        var a = new Vector(at.X, at.Y);
        return (next, a - (a - pan) * f);
    }

    /// <summary>Keeps a zoomed picture covering the place it is shown in: it cannot be dragged out of sight.</summary>
    internal static Vector ClampPan(Vector pan, double zoom, Size size) =>
        new(Math.Clamp(pan.X, size.Width - size.Width * zoom, 0), Math.Clamp(pan.Y, size.Height - size.Height * zoom, 0));

    private bool ShowBigPicture(Line line)
    {
        var bytes = _session?.PictureBytes(line);
        if (bytes == null) return false;
        try
        {
            using var ms = new MemoryStream(bytes);
            BigPicture.Source = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(ms, 1600);
            BigPicture.Animation = line.Animation;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { return false; }
        _bigLine = line;
        SetPictureZoom(1, default);
        var all = _current is { } chat ? PicturesOf(chat.Shown) : new List<Line>();
        PictureCount.Text = PictureCountText(all.IndexOf(line), all.Count);
        PictureCaption.Text = line.Text;
        PictureCaption.IsVisible = line.Text.Length > 0;
        PicturePanel.IsVisible = true;
        return true;
    }

    // The next (+1) or previous (-1) picture of the chat; nothing past the first or the last.
    private void StepPicture(int step)
    {
        if (_current is not { } chat || _bigLine is not { } line) return;
        var all = PicturesOf(chat.Shown);
        int at = all.IndexOf(line) + step;
        if (at >= 0 && at < all.Count) ShowBigPicture(all[at]);
    }

    private void SetPictureZoom(double zoom, Vector pan)
    {
        _zoom = zoom;
        _pan = zoom <= 1 ? default : ClampPan(pan, zoom, PictureHost.Bounds.Size);
        BigPicture.RenderTransform = new MatrixTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan.X, _pan.Y));
    }

    private void PicturePressed(object? sender, PointerPressedEventArgs e)
    {
        var at = e.GetPosition(PictureHost);
        _fingers[e.Pointer.Id] = at;
        e.Pointer.Capture(PictureHost);
        if (_fingers.Count == 2)
        {
            var two = _fingers.Values.ToArray();
            _pinchDistance = Math.Max(1, Distance(two[0], two[1]));
            _pinchZoom = _zoom;
            _pinchMiddle = Middle(two[0], two[1]);
            _swipeFrom = null;
        }
        else if (_fingers.Count == 1) _swipeFrom = _zoom <= 1 ? at : null;
    }

    private void PictureMoved(object? sender, PointerEventArgs e)
    {
        if (!_fingers.TryGetValue(e.Pointer.Id, out var was)) return;
        var at = e.GetPosition(PictureHost);
        _fingers[e.Pointer.Id] = at;
        if (_fingers.Count >= 2)
        {
            var two = _fingers.Values.Take(2).ToArray();
            var middle = Middle(two[0], two[1]);
            // Zoom about where the fingers are, and follow them as they move together.
            var (zoom, pan) = ZoomAt(_zoom, _pan + (middle - _pinchMiddle), middle, _pinchZoom * Distance(two[0], two[1]) / _pinchDistance / _zoom);
            _pinchMiddle = middle;
            SetPictureZoom(zoom, pan);
        }
        else if (_zoom > 1) SetPictureZoom(_zoom, _pan + (at - was));
    }

    private void PictureReleased(object? sender, PointerReleasedEventArgs e)
    {
        var at = e.GetPosition(PictureHost);
        if (_fingers.Count == 1 && _swipeFrom is { } from && _zoom <= 1)
        {
            var moved = at - from;
            if (Math.Abs(moved.X) > SwipeAfter && Math.Abs(moved.X) > Math.Abs(moved.Y) * 1.5) StepPicture(moved.X < 0 ? 1 : -1);
        }
        LetGo(e.Pointer.Id);
    }

    private void PictureCaptureLost(object? sender, PointerCaptureLostEventArgs e) => LetGo(e.Pointer.Id);

    private void LetGo(long id)
    {
        _fingers.Remove(id);
        _swipeFrom = null;
        // The finger left on the screen after a pinch carries on dragging from where it is now.
        if (_fingers.Count == 1) _pinchDistance = 0;
    }

    private void PictureDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_zoom > 1) SetPictureZoom(1, default);
        else
        {
            var (zoom, pan) = ZoomAt(1, default, e.GetPosition(PictureHost), 2.5);
            SetPictureZoom(zoom, pan);
        }
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static Point Middle(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
}
