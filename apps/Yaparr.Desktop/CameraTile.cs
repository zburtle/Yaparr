using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Yaparr.Chat;
using Yaparr.Screen;

namespace Yaparr.Desktop;

/// <summary>
/// One person's camera in a call: the picture, with their name under it. It decodes a stream of the kind <see cref="ScreenSharer.CameraKind"/> (someone else's), or
/// the frames this device is sending (your own, shown mirrored as a mirror would). The newest picture is drawn; there is no playout queue, since a face needs no more.
/// Its size is set by the <see cref="CameraGrid"/> it is in.
/// </summary>
public sealed class CameraTile : Border
{
    private readonly ScreenViewer _viewer;
    private readonly MediaView? _view;
    private readonly Image _picture = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _waiting = new() { Text = "Starting the camera\u2026", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White, Opacity = 0.7 };
    private WriteableBitmap? _bitmap;
    private Picture? _newest;
    private int _posted;
    private bool _disposed;

    public string Id { get; }

    public CameraTile(string id, string name, IMediaFrameSource frames, bool mine)
    {
        Id = id;
        _view = frames as MediaView;
        // The size is the grid's to give (see CameraGrid): the biggest the room allows.
        CornerRadius = new CornerRadius(10);
        ClipToBounds = true;
        Background = Brushes.Black;
        if (mine) _picture.RenderTransform = new ScaleTransform(-1, 1);
        var label = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2),
            Margin = new Thickness(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new TextBlock { Text = mine ? "You" : name, Foreground = Brushes.White, FontSize = 12 },
        };
        Child = new Panel { Children = { _picture, _waiting, label } };
        ToolTip.SetTip(this, name);
        _viewer = new ScreenViewer(frames);
        _viewer.PictureReceived += OnPicture;
        _viewer.Failed += ex => Dispatcher.UIThread.Post(() => { _waiting.IsVisible = true; _waiting.Text = "The camera stopped: " + ex.Message; });
    }

    // Keeps the newest picture and draws it on the UI thread (one post at a time; a picture that comes before the last was drawn takes its place).
    private void OnPicture(Picture picture)
    {
        var old = Interlocked.Exchange(ref _newest, picture);
        if (old != null) _viewer.Return(old);
        if (Interlocked.Exchange(ref _posted, 1) == 0) Dispatcher.UIThread.Post(Draw);
    }

    private void Draw()
    {
        Interlocked.Exchange(ref _posted, 0);
        var picture = Interlocked.Exchange(ref _newest, null);
        if (picture == null || _disposed) { if (picture != null) _viewer.Return(picture); return; }
        if (_bitmap == null || _bitmap.PixelSize.Width != picture.Width || _bitmap.PixelSize.Height != picture.Height)
        {
            _bitmap = new WriteableBitmap(new PixelSize(picture.Width, picture.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            _picture.Source = _bitmap;
        }
        using (var fb = _bitmap.Lock())
        {
            int row = picture.Width * 4;
            if (fb.RowBytes == row) Marshal.Copy(picture.Bgra, 0, fb.Address, row * picture.Height);
            else
                for (int y = 0; y < picture.Height; y++)
                    Marshal.Copy(picture.Bgra, y * row, fb.Address + y * fb.RowBytes, row);
        }
        _viewer.Return(picture);
        _picture.InvalidateVisual();
        _waiting.IsVisible = false;
    }

    /// <summary>Stops decoding, and stops watching the stream when it is someone else's.</summary>
    public void Stop()
    {
        if (_disposed) return;
        _disposed = true;
        _viewer.Dispose();
        _view?.Dispose();
    }
}
