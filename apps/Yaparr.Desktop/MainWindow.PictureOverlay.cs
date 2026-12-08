using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Yaparr.Desktop;

// A picture from the chat, shown large over the window. Taking the window's own space (rather than opening another window)
// keeps it a quick look: a click anywhere or Escape puts it away. The wheel (or + and -) zooms in at the pointer and a drag moves a zoomed picture
// about; 0 fits it again. Left and Right, or the arrows at the sides, go to the other pictures of the chat on show.
public partial class MainWindow
{
    private readonly List<MessageVm> _pictures = new();
    private int _pictureAt = -1;
    private double _pictureZoom = 1;
    private Point _picturePan;
    private Point? _picturePressAt;
    private Point _picturePanStart;
    private bool _picturePanned;

    /// <summary>Shows a picture large. Given the message it belongs to, the other pictures of the chat are a key press away.</summary>
    internal void ShowPicture(byte[] data, int pixelWidth, int pixelHeight, MessageVm? from = null)
    {
        _pictures.Clear();
        _pictureAt = -1;
        if (from != null && _selected is { } conv)
        {
            _pictures.AddRange(PicturesOf(conv.Messages));
            _pictureAt = _pictures.IndexOf(from);
            if (_pictureAt < 0) _pictures.Clear();
        }
        ShowPictureData(data, pixelWidth, pixelHeight);
        PictureOverlay.IsVisible = true;
        PictureOverlay.Focus();
    }

    /// <summary>The messages of a chat with a picture that is on this computer, oldest first.</summary>
    internal static IEnumerable<MessageVm> PicturesOf(IEnumerable<MessageVm> messages) =>
        messages.Where(m => !m.IsMarker && m.Image is { Length: > 0 } && m.PixelWidth > 0 && m.PixelHeight > 0);

    private void ShowPictureData(byte[] data, int pixelWidth, int pixelHeight)
    {
        PictureHost.Child = new PictureView { Fit = true, Data = data, PixelWidth = pixelWidth, PixelHeight = pixelHeight };
        SetPictureZoom(1, default);
    }

    private void StepPicture(int step)
    {
        int to = _pictureAt + step;
        if (_pictureAt < 0 || to < 0 || to >= _pictures.Count || _pictures[to].Image is not { } data) return;
        _pictureAt = to;
        ShowPictureData(data, _pictures[to].PixelWidth, _pictures[to].PixelHeight);
    }

    private void SetPictureZoom(double zoom, Point pan)
    {
        _pictureZoom = zoom;
        _picturePan = pan;
        PictureHost.RenderTransform = zoom == 1 ? null : new MatrixTransform(new Matrix(zoom, 0, 0, zoom, pan.X, pan.Y));
        PicturePrevious.IsVisible = _pictureAt > 0;
        PictureNext.IsVisible = _pictureAt >= 0 && _pictureAt < _pictures.Count - 1;
        PictureCaption.Text = PictureCaptionFor(_pictureAt, _pictures.Count, zoom);
    }

    /// <summary>The line under the picture: where it is among the chat's pictures, and what can be done.</summary>
    internal static string PictureCaptionFor(int at, int count, double zoom) =>
        (at >= 0 && count > 1 ? $"{at + 1} of {count} · " : "")
        + (zoom > 1 ? $"{zoom * 100:0}% · drag to move · 0 to fit" : "Scroll to zoom · Esc to close");

    public const double MaxPictureZoom = 8;

    /// <summary>
    /// Zooms by <paramref name="factor"/> keeping the point <paramref name="at"/> where it is (both in the picture's own unzoomed place: the zoom
    /// grows from its top left corner and <paramref name="pan"/> is how far it is moved). Never smaller than the fitted size; back there it is not moved.
    /// </summary>
    internal static (double Zoom, Point Pan) ZoomPictureAt(double zoom, Point pan, Point at, double factor)
    {
        double to = Math.Clamp(zoom * factor, 1, MaxPictureZoom);
        if (to <= 1.0001) return (1, default);
        double x = (at.X - pan.X) / zoom, y = (at.Y - pan.Y) / zoom;   // the point of the picture under "at"
        return (to, new Point(at.X - x * to, at.Y - y * to));
    }

    // A point of the overlay, in the picture's own unzoomed place.
    private Point PicturePoint(Point inFrame) => new(inFrame.X - PictureHost.Bounds.X, inFrame.Y - PictureHost.Bounds.Y);

    private Point PictureMiddle() => PicturePoint(new Point(PictureFrame.Bounds.Width / 2, PictureFrame.Bounds.Height / 2));

    private void ZoomPicture(double factor, Point at)
    {
        var (zoom, pan) = ZoomPictureAt(_pictureZoom, _picturePan, at, factor);
        SetPictureZoom(zoom, pan);
    }

    // Saves the picture of the message under the cursor to a file of your choice, exactly as it was sent (a GIF keeps its animation).
    private async void SavePicture_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is not MessageVm { Image: { } data, Attachment: { } attachment }) return;
        var name = SafeFileName(attachment.FileName, attachment.Mime);
        var kind = attachment.Mime switch
        {
            "image/gif" => new Avalonia.Platform.Storage.FilePickerFileType("GIF") { Patterns = new[] { "*.gif" } },
            "image/png" => new Avalonia.Platform.Storage.FilePickerFileType("PNG") { Patterns = new[] { "*.png" } },
            "image/webp" => new Avalonia.Platform.Storage.FilePickerFileType("WebP") { Patterns = new[] { "*.webp" } },
            _ => new Avalonia.Platform.Storage.FilePickerFileType("JPEG") { Patterns = new[] { "*.jpg", "*.jpeg" } },
        };
        try
        {
            var path = await Dialogs.PickSaveAsync(this, "Save picture", name, kind);
            if (path == null) return;
            await File.WriteAllBytesAsync(path, data);
            StatusText.Text = "Saved " + Path.GetFileName(path) + ".";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.MessageAsync(this, "Yaparr", "Couldn't save the picture: " + ex.Message);
        }
    }

    // The name it was sent under, cleaned of anything a file name cannot hold, with the extension its type needs.
    internal static string SafeFileName(string? sent, string mime)
    {
        var extension = mime switch { "image/gif" => ".gif", "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" };
        var name = new string((sent ?? "").Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim().TrimStart('.');
        if (name.Length == 0) name = "picture";
        return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : Path.ChangeExtension(name, extension);
    }

    private void ClosePicture()
    {
        PictureOverlay.IsVisible = false;
        PictureHost.Child = null;   // leaving the screen also stops a GIF playing
        PictureHost.RenderTransform = null;
        _pictures.Clear();
        _pictureAt = -1;
        _picturePressAt = null;
    }

    // ---- the pointer: a click closes, a drag moves a zoomed picture, the wheel zooms ----

    private void PictureOverlay_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(PictureOverlay).Properties.IsLeftButtonPressed) return;
        _picturePressAt = e.GetPosition(PictureOverlay);
        _picturePanStart = _picturePan;
        _picturePanned = false;
        e.Pointer.Capture(PictureOverlay);
    }

    private void PictureOverlay_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_picturePressAt is not { } start || !e.GetCurrentPoint(PictureOverlay).Properties.IsLeftButtonPressed) return;
        var now = e.GetPosition(PictureOverlay);
        double dx = now.X - start.X, dy = now.Y - start.Y;
        if (!_picturePanned && Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return;
        _picturePanned = true;
        if (_pictureZoom > 1) SetPictureZoom(_pictureZoom, new Point(_picturePanStart.X + dx, _picturePanStart.Y + dy));
    }

    private void PictureOverlay_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        e.Pointer.Capture(null);
        bool click = _picturePressAt != null && !_picturePanned;
        _picturePressAt = null;
        if (click) ClosePicture();
    }

    private void PictureOverlay_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0) return;
        ZoomPicture(Math.Pow(1.25, e.Delta.Y), PicturePoint(e.GetPosition(PictureFrame)));
        e.Handled = true;
    }

    private void PicturePrevious_Click(object? sender, RoutedEventArgs e) { StepPicture(-1); PictureOverlay.Focus(); }

    private void PictureNext_Click(object? sender, RoutedEventArgs e) { StepPicture(1); PictureOverlay.Focus(); }

    private void PictureOverlay_KeyDown(object? sender, KeyEventArgs e)
    {
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) != 0) return;   // Ctrl+= and the like are the window's
        switch (e.Key)
        {
            case Key.Escape: ClosePicture(); break;
            case Key.Left: StepPicture(-1); break;
            case Key.Right: StepPicture(1); break;
            case Key.OemPlus or Key.Add: ZoomPicture(1.25, PictureMiddle()); break;
            case Key.OemMinus or Key.Subtract: ZoomPicture(1 / 1.25, PictureMiddle()); break;
            case Key.D0 or Key.NumPad0: SetPictureZoom(1, default); break;
            default: return;
        }
        e.Handled = true;
    }
}
