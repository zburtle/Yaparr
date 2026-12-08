using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;

namespace Yaparr.Desktop;

/// <summary>
/// Shows a picture from its bytes, with a tiny preview until the real one has loaded. GIFs are played frame by frame
/// while the control is on screen; Avalonia itself only draws the first frame.
/// </summary>
public sealed class PictureView : Control
{
    private const double MaxShownWidth = 320, MaxShownHeight = 260;
    private const int MaxAnimatedPixels = 1_500_000;

    public static readonly StyledProperty<byte[]?> DataProperty = AvaloniaProperty.Register<PictureView, byte[]?>(nameof(Data));
    public static readonly StyledProperty<byte[]?> ThumbnailProperty = AvaloniaProperty.Register<PictureView, byte[]?>(nameof(Thumbnail));
    public static readonly StyledProperty<int> PixelWidthProperty = AvaloniaProperty.Register<PictureView, int>(nameof(PixelWidth));
    public static readonly StyledProperty<int> PixelHeightProperty = AvaloniaProperty.Register<PictureView, int>(nameof(PixelHeight));

    private int _version;
    private IImage? _thumb, _full;
    private SKCodec? _codec;
    private SKBitmap? _buffer;
    private SKBitmap? _scaled;
    private SKImageInfo _info;
    private SKCodecFrameInfo[] _frames = Array.Empty<SKCodecFrameInfo>();
    private WriteableBitmap? _frameBitmap;
    private int _frame, _bufferFrame = -1;
    private DispatcherTimer? _timer;

    static PictureView()
    {
        AffectsMeasure<PictureView>(PixelWidthProperty, PixelHeightProperty);
        AffectsRender<PictureView>(DataProperty, ThumbnailProperty);
    }

    public byte[]? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public byte[]? Thumbnail { get => GetValue(ThumbnailProperty); set => SetValue(ThumbnailProperty, value); }
    public int PixelWidth { get => GetValue(PixelWidthProperty); set => SetValue(PixelWidthProperty, value); }
    public int PixelHeight { get => GetValue(PixelHeightProperty); set => SetValue(PixelHeightProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataProperty) Reload();
        else if (change.Property == ThumbnailProperty) LoadThumbnail();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_thumb == null) LoadThumbnail();
        StartAnimation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer?.Stop();
    }

    private void LoadThumbnail()
    {
        _thumb = null;
        if (Thumbnail is { Length: > 0 } bytes)
        {
            try { _thumb = new Bitmap(new MemoryStream(bytes)); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { }
        }
        InvalidateVisual();
    }

    private void Reload()
    {
        _timer?.Stop();
        _timer = null;
        _codec?.Dispose();
        _codec = null;
        _buffer?.Dispose();
        _buffer = null;
        _scaled?.Dispose();
        _scaled = null;
        _frameBitmap = null;
        _full = null;
        _bufferFrame = -1;
        _frame = 0;
        InvalidateVisual();
        if (Data is { Length: > 0 } data) _ = DecodeAsync(data, ++_version);
    }

    private async Task DecodeAsync(byte[] data, int version)
    {
        try
        {
            bool gif = data.Length > 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F';
            if (gif)
            {
                var codec = await Task.Run(() => SKCodec.Create(SKData.CreateCopy(data))).ConfigureAwait(true);
                if (version != _version || codec == null) { codec?.Dispose(); if (codec == null) await ShowStillAsync(data, version); return; }
                if (codec.FrameCount > 1 && (long)codec.Info.Width * codec.Info.Height <= MaxAnimatedPixels)
                {
                    StartGif(codec);
                    return;
                }
                codec.Dispose();
            }
            await ShowStillAsync(data, version);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException) { }
    }

    private async Task ShowStillAsync(byte[] data, int version)
    {
        var bitmap = await Task.Run(() => new Bitmap(new MemoryStream(data))).ConfigureAwait(true);
        if (version != _version) { bitmap.Dispose(); return; }
        _full = bitmap;
        InvalidateVisual();
    }

    private void StartGif(SKCodec codec)
    {
        _codec = codec;
        _info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _buffer = new SKBitmap(_info);
        _frames = codec.FrameInfo;
        // Small players (the shelf) keep the frames at the size they are shown, so many of them can play at once.
        int shownWidth = _info.Width, shownHeight = _info.Height;
        if (MaxFrameSide > 0 && Math.Max(_info.Width, _info.Height) > MaxFrameSide)
        {
            double scale = (double)MaxFrameSide / Math.Max(_info.Width, _info.Height);
            shownWidth = Math.Max(1, (int)(_info.Width * scale));
            shownHeight = Math.Max(1, (int)(_info.Height * scale));
            _scaled = new SKBitmap(new SKImageInfo(shownWidth, shownHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        }
        _frameBitmap = new WriteableBitmap(new PixelSize(shownWidth, shownHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        ShowFrame(0);
        _full = _frameBitmap;
        StartAnimation();
    }

    private void StartAnimation()
    {
        if (_codec == null || _frames.Length < 2 || VisualRoot == null) return;
        _timer ??= new DispatcherTimer();
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Interval = FrameDelay(_frame);
        _timer.Start();
    }

    private TimeSpan FrameDelay(int frame) => TimeSpan.FromMilliseconds(Math.Max(20, _frames[frame].Duration <= 0 ? 100 : _frames[frame].Duration));

    private void OnTick(object? sender, EventArgs e)
    {
        if (_codec == null) return;
        try { ShowFrame((_frame + 1) % _frames.Length); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { _timer?.Stop(); return; }
        if (_timer != null) _timer.Interval = FrameDelay(_frame);
        InvalidateVisual();
    }

    // Frames build on the one before them, so the buffer keeps the last decoded frame and is reused when it is the one needed.
    private void ShowFrame(int index)
    {
        if (_codec == null || _buffer == null || _frameBitmap == null) return;
        int required = _frames[index].RequiredFrame;
        bool reuse = required >= 0 && required == _bufferFrame;
        if (!reuse) _buffer.Erase(SKColors.Transparent);
        var options = new SKCodecOptions(index, reuse ? required : -1);
        if (_codec.GetPixels(_info, _buffer.GetPixels(), options) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            _bufferFrame = -1;
            return;
        }
        _bufferFrame = index;
        _frame = index;

        var shown = _buffer;
        if (_scaled != null)
        {
            shown.ScalePixels(_scaled, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            shown = _scaled;
        }
        using var fb = _frameBitmap.Lock();
        var source = shown.GetPixels();
        int row = Math.Min(shown.RowBytes, fb.RowBytes);
        var line = new byte[row];
        for (int y = 0; y < shown.Height; y++)
        {
            Marshal.Copy(source + y * shown.RowBytes, line, 0, row);
            Marshal.Copy(line, 0, fb.Address + y * fb.RowBytes, row);
        }
    }

    /// <summary>When above zero, an animated picture keeps its frames at no more than this many pixels on a side (for small players).</summary>
    public int MaxFrameSide { get; init; }

    /// <summary>Fill the space given (keeping the shape, up to three times the real size) instead of the small size used in the chat.</summary>
    public bool Fit { get; init; }

    protected override Size MeasureOverride(Size availableSize)
    {
        int w = PixelWidth, h = PixelHeight;
        if (w <= 0 || h <= 0) return default;
        if (Fit && !double.IsInfinity(availableSize.Width) && !double.IsInfinity(availableSize.Height))
        {
            double fit = Math.Min(3.0, Math.Min(availableSize.Width / w, availableSize.Height / h));
            return new Size(w * fit, h * fit);
        }
        double scale = Math.Min(1.0, Math.Min(MaxShownWidth / w, MaxShownHeight / h));
        return new Size(Math.Max(24, w * scale), Math.Max(24, h * scale));
    }

    // A click on a picture in the chat opens it large in a window of its own.
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (Fit || e.InitialPressMouseButton != MouseButton.Left || Data is not { Length: > 0 } data || _full == null) return;
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;
        window.ShowPicture(data, PixelWidth, PixelHeight, DataContext as MessageVm);
        e.Handled = true;
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        if (!Fit && _full != null) Cursor = new Cursor(StandardCursorType.Hand);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        var clip = new RoundedRect(bounds, Fit ? 0 : 10);
        var image = _full ?? _thumb;
        if (image == null)
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 128, 128, 128)), null, clip);
            return;
        }
        using (context.PushClip(clip))
            context.DrawImage(image, new Rect(image.Size), bounds);
    }
}
