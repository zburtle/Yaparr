using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Yaparr.AndroidApp;

/// <summary>
/// One person's camera in the call, as a tile in the voice panel: the phone's video decoder draws on a surface of its own (<see cref="ScreenSurfaceHost"/>), with the
/// name under it (a native view is drawn above the page, so nothing can be laid over the picture). Its data context is the camera's <see cref="ShareItem"/>; <see cref="Opener"/> (set by the page) starts the picture when Android has made the surface.
/// </summary>
internal sealed class CameraTileView : StackPanel
{
    /// <summary>Starts showing a camera on a surface, or gives null when it cannot be; the page sets it once there is a session.</summary>
    public static Func<ShareItem, Android.Views.Surface, Action<int, int>, IDisposable?>? Opener { get; set; }

    private readonly ScreenSurfaceHost _host = new();
    private readonly TextBlock _name = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 3, 2, 0) };
    private double _boxWidth = 160, _boxHeight = 90;   // the picture's room, from the width the grid gives the tile
    private (int Width, int Height) _picture;
    private readonly Border _box;
    private IDisposable? _watch;

    public CameraTileView()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        // The host needs a size of its own: without one Android leaves the native view as big as the page.
        _host.Width = _boxWidth;
        _host.Height = _boxHeight;
        _host.HorizontalAlignment = HorizontalAlignment.Center;
        _host.VerticalAlignment = VerticalAlignment.Center;
        _box = new Border { Width = _boxWidth, Height = _boxHeight, Background = Brushes.Black, CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = _host };
        Children.Add(_box);
        Children.Add(_name);
        _host.SurfaceReady += surface => Dispatcher.UIThread.Post(() => Start(surface));
        _host.SurfaceLost += Stop;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // The grid gives the tile its width; the picture's room is 16 by 9 of it.
        if (finalSize.Width > 0 && Math.Abs(finalSize.Width - _boxWidth) > 0.5)
        {
            _boxWidth = finalSize.Width;
            _boxHeight = finalSize.Width * 9 / 16;
            _box.Width = _boxWidth;
            _box.Height = _boxHeight;
            FitPicture();
        }
        return base.ArrangeOverride(finalSize);
    }

    private void FitPicture()
    {
        var (width, height) = _picture;
        if (width <= 0 || height <= 0) { _host.Width = _boxWidth; _host.Height = _boxHeight; return; }
        double scale = Math.Min(_boxWidth / width, _boxHeight / height);
        _host.Width = width * scale;
        _host.Height = height * scale;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Stop();
        _picture = default;
        _name.Text = (DataContext as ShareItem)?.Name ?? "";
        if (_host.CurrentSurface is { } surface) Start(surface);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Stop();
    }

    private void Start(Android.Views.Surface surface)
    {
        if (_watch != null || DataContext is not ShareItem camera || Opener is not { } open) return;
        // Someone else's picture keeps its shape inside the tile (a phone held upright sends a tall one); your own is drawn in shape already.
        void Fit(int width, int height) => Dispatcher.UIThread.Post(() =>
        {
            if (width <= 0 || height <= 0) return;
            _picture = (width, height);
            FitPicture();
        });
        try { _watch = open(camera, surface, Fit); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { Android.Util.Log.Warn("Yaparr", "camera tile: " + ex.Message); }
    }

    private void Stop()
    {
        var watch = _watch;
        _watch = null;
        try { watch?.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Android.Util.Log.Warn("Yaparr", "stopping a camera tile: " + ex.Message); }
    }
}
