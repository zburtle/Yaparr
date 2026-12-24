using System.Diagnostics;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace Yaparr.Screen;

/// <summary>
/// Windows Graphics Capture, or on Linux an X11 screen (FFmpeg's <c>x11grab</c> device), inside this program, through FFmpeg's libraries instead of a separate FFmpeg that writes raw pictures to a pipe: the same
/// filter chain (<see cref="FfmpegArgs.CaptureFilter"/>: capture, copy back to memory, scale to fit, NV12), run as a filter graph whose output is pulled
/// here, so a picture goes from the capture to the encoder without a child process, a pipe, or a copy in between. (On X11 the pictures are read from the
/// device, put into a graph that scales and converts them the same way, and pulled from it: x11grab hands over a picture at the frame rate whether or not the
/// screen changed, and there is nothing on a graphics card to keep them on.)
/// <para>
/// The capture hands over pictures when the screen changes (about 50 a second when something moves, none when nothing does), so a thread pulls them
/// and keeps the newest; <see cref="TakeNewest"/> gives the share the picture to encode at each tick of its own clock, which repeats the last one when
/// there is no new one. That makes the pictures reach the encoder at an even pace (the command-line FFmpeg tops the stream up with copies that arrive
/// in bursts, which showed as 60 to 90% of the pictures arriving straight after another).
/// </para>
/// </summary>
public sealed unsafe class InProcessCapture : IDisposable
{
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint milliseconds);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint milliseconds);

    private readonly object _gate = new();
    private AVFilterGraph* _graph;
    private AVFilterContext* _sink;
    private AVFrame* _newest;          // the newest picture, one reference held here
    private long _newestSeq, _taken;   // which picture that is, and which the share last took
    private long _newestAt;            // Stopwatch ticks when it arrived
    private readonly Thread _thread;
    private volatile bool _stop;
    private string? _ended;            // why no more pictures are coming: null while they are
    private bool _timerRaised;
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _pictures, _emptyPolls;
    private AVBufferRef* _hardwareFrames;   // with pictures on the card: what the encoder needs to read them
    private const int BuffersrcKeepRef = 8;   // AV_BUFFERSRC_FLAG_KEEP_REF
    private AVFormatContext* _x11;          // on X11: the screen grabber that the pictures are read from
    private AVFilterContext* _x11Source;    // and where they go into the graph
    private AVPixelFormat _x11Format;
    private int _x11Width, _x11Height;
    private AVCodecContext* _cameraDecoder;  // with a camera: what turns its pictures (MJPEG, or raw) into frames; the device is _x11
    private readonly ScreenOptions? _camera;
    private volatile BackgroundBlur? _blur;   // with a camera: blurs what is behind the person, while set

    /// <summary>With a camera: what blurs the background of each picture before it goes to the encoder, or null to send the pictures as they are.</summary>
    public BackgroundBlur? Blur { get => _blur; set => _blur = value; }

    /// <summary>The size of the pictures (known once the first has come; see <see cref="WaitForFirstAsync"/>).</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>The filter chain, as FFmpeg's own text, for the log.</summary>
    public string Graph { get; }

    /// <summary>Pictures the capture has handed over so far.</summary>
    public long Pictures => Interlocked.Read(ref _pictures);

    /// <summary>How many times the capture was asked and had nothing yet (each costs a short sleep).</summary>
    public long EmptyPolls => Interlocked.Read(ref _emptyPolls);

    /// <summary>The size of one picture handed to the encoder: NV12, so 12 bits a pixel.</summary>
    public int PictureBytes => Width * Height * 3 / 2;

    /// <summary>The pictures stay on the graphics card (Direct3D 11 textures) and the encoder reads them there.</summary>
    public bool OnCard { get; }

    /// <summary>With the pictures on the card: the frames context to give the encoder (a reference is held here; the encoder takes its own).</summary>
    internal AVBufferRef* HardwareFrames => _hardwareFrames;

    public InProcessCapture(ScreenOptions options, bool onCard = false, BackgroundBlur? blur = null)
    {
        OnCard = onCard;
        _blur = blur;
        bool camera = options.Camera != null;
        if (camera && onCard) throw new InvalidOperationException("A camera's pictures are read from memory: there is no graphics card to keep them on.");
        bool x11 = !camera && OperatingSystem.IsLinux() && options.X11Display is { Length: > 0 };
        bool mac = !camera && OperatingSystem.IsMacOS(), macWindow;
        if (mac) x11 = true;   // a Mac screen is read like an X11 one: pictures of plain pixels from an FFmpeg device, in memory
        macWindow = mac && options.WindowHandle != null;   // a Mac window is not an FFmpeg device: it is asked for as pictures (MacWindows)
        if (!camera && !x11 && !OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Capture in this program is for Windows Graphics Capture, a Mac screen and, on Linux, an X11 screen.");
        if (x11 && onCard) throw new InvalidOperationException("A copied screen is read from memory: there is no graphics card to keep its pictures on.");
        if (!FfmpegLibraries.TryLoad(out var why)) throw new PlatformNotSupportedException(why);
        Graph = camera ? CameraGraphText(options)
              : macWindow ? MacWindowGraphText(options)
              : x11 ? (mac ? MacGraphText(options) : X11GraphText(options))
                    : (onCard ? FfmpegArgs.CaptureFilterOnCard(options) : FfmpegArgs.CaptureFilter(options))
                      ?? throw new InvalidOperationException("The size of the picture is not known, so it cannot be scaled on the graphics card.");
        _graph = ffmpeg.avfilter_graph_alloc();
        try
        {
            AVFilterContext* sink = null;
            Check(ffmpeg.avfilter_graph_create_filter(&sink, ffmpeg.avfilter_get_by_name("buffersink"), "out", null, null, _graph), "creating the end of the capture graph");
            _sink = sink;
            if (camera) OpenCamera(options);
            else if (macWindow) BuildMacWindow(options, sink);
            else if (x11) BuildX11(options, sink, mac);
            else
            {
                var inputs = ffmpeg.avfilter_inout_alloc();
                inputs->name = ffmpeg.av_strdup("out");
                inputs->filter_ctx = sink;
                inputs->pad_idx = 0;
                inputs->next = null;
                AVFilterInOut* outputs = null;
                // Where FFmpeg lacks the capture filter or the options of the October 2026 fixes it says so here; the message is kept as it is, because the share
                // looks for those words to tell the person that the libraries are too old.
                int parsed = ffmpeg.avfilter_graph_parse_ptr(_graph, Graph, &inputs, &outputs, null);
                ffmpeg.avfilter_inout_free(&inputs);
                ffmpeg.avfilter_inout_free(&outputs);
                Check(parsed, "building the capture graph");
                Check(ffmpeg.avfilter_graph_config(_graph, null), "starting the capture");
                if (onCard)
                {
                    var frames = ffmpeg.av_buffersink_get_hw_frames_ctx(_sink);
                    if (frames == null) throw new InvalidOperationException("The capture does not keep its pictures on the graphics card.");
                    _hardwareFrames = ffmpeg.av_buffer_ref(frames);
                }
            }
        }
        catch
        {
            Dispose();
            throw;
        }
        // Without this the wait for the next picture is a sleep of up to 15 ms, which is nearly a whole picture at 60 a second (Windows).
        if (OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0) _timerRaised = true;
        if (camera) _camera = options;
        _thread = new Thread(camera ? PullCamera : macWindow ? PullMacWindow : x11 ? PullX11 : Pull) { IsBackground = true, Name = camera ? "Camera capture" : "Screen capture" };
        _thread.Start();
    }

    // ---- A camera

    private static string CameraGraphText(ScreenOptions o) => $"{o.Camera!.Format} -i \"{o.Camera.Url}\"  ->  decode  ->  {X11Scale(o)}";

    // Opens the camera, asking for the box at the share's frame rate first, then the box at the camera's own rate (cameras often have 30 a second only), then
    // whatever the camera gives (it is scaled to fit afterwards); and the
    // decoder for what it sends. The graph after it is made when the first picture says what size and kind it is.
    private void OpenCamera(ScreenOptions o)
    {
        ffmpeg.avdevice_register_all();
        var camera = o.Camera!;
        var format = ffmpeg.av_find_input_format(camera.Format);
        if (format == null) throw new PlatformNotSupportedException("These FFmpeg libraries have no camera device. Update FFmpeg (Yaparr.FFmpeg ffmpeg-12 or newer).");
        var c = System.Globalization.CultureInfo.InvariantCulture;
        int opened = -1;
        AVFormatContext* context = null;
        foreach (var (size, rate) in new[] { (true, true), (true, false), (false, false) })
        {
            AVDictionary* options = null;
            if (size) ffmpeg.av_dict_set(&options, "video_size", $"{o.MaxWidth}x{o.MaxHeight}", 0);
            if (rate) ffmpeg.av_dict_set(&options, "framerate", o.Fps.ToString(c), 0);
            if (camera.Format == "dshow") ffmpeg.av_dict_set(&options, "rtbufsize", "64M", 0);   // the default buffer drops pictures of a 720p camera
            context = null;
            opened = ffmpeg.avformat_open_input(&context, camera.Url, format, &options);
            ffmpeg.av_dict_free(&options);
            if (opened >= 0) break;
        }
        Check(opened, $"opening the camera ({camera.Description})");
        _x11 = context;
        if (context->nb_streams < 1) throw new InvalidOperationException("The camera gave no picture.");
        var parameters = context->streams[0]->codecpar;
        var decoder = ffmpeg.avcodec_find_decoder(parameters->codec_id);
        if (decoder == null) throw new PlatformNotSupportedException($"These FFmpeg libraries cannot read what this camera sends ({ffmpeg.avcodec_get_name(parameters->codec_id)}).");
        _cameraDecoder = ffmpeg.avcodec_alloc_context3(decoder);
        Check(ffmpeg.avcodec_parameters_to_context(_cameraDecoder, parameters), "setting up the camera's decoder");
        _cameraDecoder->time_base = context->streams[0]->time_base;
        Check(ffmpeg.avcodec_open2(_cameraDecoder, decoder, null), "starting the camera's decoder");
    }

    // The graph after the camera, for pictures of this size and kind: scaled to fit the box and made NV12, as for an X11 screen.
    private void BuildCameraGraph(AVFrame* first, ScreenOptions o)
    {
        var timeBase = _x11->streams[0]->time_base;
        string args = $"video_size={first->width}x{first->height}:pix_fmt={first->format}:time_base={timeBase.num}/{timeBase.den}:pixel_aspect=1/1"
                      + $":colorspace={(int)first->colorspace}:range={(int)first->color_range}";
        AVFilterContext* source = null;
        Check(ffmpeg.avfilter_graph_create_filter(&source, ffmpeg.avfilter_get_by_name("buffer"), "in", args, null, _graph), "creating the start of the camera graph");
        _x11Source = source;
        var inputs = ffmpeg.avfilter_inout_alloc();
        var outputs = ffmpeg.avfilter_inout_alloc();
        outputs->name = ffmpeg.av_strdup("in");
        outputs->filter_ctx = source;
        outputs->pad_idx = 0;
        outputs->next = null;
        inputs->name = ffmpeg.av_strdup("out");
        inputs->filter_ctx = _sink;
        inputs->pad_idx = 0;
        inputs->next = null;
        int parsed = ffmpeg.avfilter_graph_parse_ptr(_graph, X11Scale(o), &inputs, &outputs, null);
        ffmpeg.avfilter_inout_free(&inputs);
        ffmpeg.avfilter_inout_free(&outputs);
        Check(parsed, "building the camera graph");
        Check(ffmpeg.avfilter_graph_config(_graph, null), "starting the camera");
        (_x11Width, _x11Height, _x11Format) = (first->width, first->height, (AVPixelFormat)first->format);
    }

    // The thread of a camera: reads what the camera sends, decodes it, puts each picture through the graph and keeps the newest.
    private void PullCamera()
    {
        var packet = ffmpeg.av_packet_alloc();
        var decoded = ffmpeg.av_frame_alloc();
        var frame = ffmpeg.av_frame_alloc();
        try
        {
            while (!_stop)
            {
                int result = ffmpeg.av_read_frame(_x11, packet);
                if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { Interlocked.Increment(ref _emptyPolls); Thread.Sleep(1); continue; }
                if (result < 0) { Finish("The camera stopped (it was unplugged, or another program took it)."); return; }
                if (packet->stream_index != 0) { ffmpeg.av_packet_unref(packet); continue; }
                int sent = ffmpeg.avcodec_send_packet(_cameraDecoder, packet);
                ffmpeg.av_packet_unref(packet);
                if (sent < 0 && sent != ffmpeg.AVERROR(ffmpeg.EAGAIN)) continue;   // one broken picture (a USB camera drops a few): the next one is fine
                while (!_stop && ffmpeg.avcodec_receive_frame(_cameraDecoder, decoded) >= 0)
                {
                    if (_x11Source == null)
                    {
                        try { BuildCameraGraph(decoded, _camera!); }
                        catch (InvalidOperationException ex) { ffmpeg.av_frame_unref(decoded); Finish(ex.Message); return; }
                    }
                    else if (decoded->width != _x11Width || decoded->height != _x11Height || decoded->format != (int)_x11Format)
                    {
                        ffmpeg.av_frame_unref(decoded);
                        Finish("The camera changed the size or kind of its pictures.");
                        return;
                    }
                    int added = ffmpeg.av_buffersrc_add_frame_flags(_x11Source, decoded, 0);
                    ffmpeg.av_frame_unref(decoded);
                    if (added < 0) { Finish("The camera stopped: " + Error(added)); return; }
                    if (!Drain(frame)) return;
                }
            }
        }
        finally
        {
            var p = packet; ffmpeg.av_packet_free(&p);
            var d = decoded; ffmpeg.av_frame_free(&d);
            var f = frame; ffmpeg.av_frame_free(&f);
        }
    }

    // Takes what the graph has made and keeps the newest; false when the capture has to stop.
    private bool Drain(AVFrame* frame)
    {
        while (!_stop)
        {
            int result = ffmpeg.av_buffersink_get_frame(_sink, frame);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) return true;
            if (result < 0) { Finish("The capture stopped: " + Error(result)); return false; }
            if (frame->format != (int)AVPixelFormat.AV_PIX_FMT_NV12) { ffmpeg.av_frame_unref(frame); Finish("The capture gave pictures that are not NV12."); return false; }
            if (_camera != null && _blur is { } blur && ffmpeg.av_frame_make_writable(frame) >= 0)
                blur.Apply(frame->data[0], frame->linesize[0], frame->data[1], frame->linesize[1], frame->width, frame->height);
            long at = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (_newest != null) { var old = _newest; ffmpeg.av_frame_free(&old); }
                _newest = ffmpeg.av_frame_clone(frame);
                _newestSeq++;
                _newestAt = at;
                if (Width == 0) { Width = frame->width; Height = frame->height; }
            }
            ffmpeg.av_frame_unref(frame);
            Interlocked.Increment(ref _pictures);
            _first.TrySetResult();
        }
        return true;
    }

    // ---- A Mac window

    private static string MacWindowGraphText(ScreenOptions o) => $"CGWindowListCreateImage {o.WindowHandle} every 1/{o.Fps} s  ->  {X11Scale(o)}";

    private long _macWindow;
    private int _macWidth, _macHeight, _macFps;
    private (byte[] Pixels, int Width, int Height, int RowBytes)? _macFirst;

    private void BuildMacWindow(ScreenOptions o, AVFilterContext* sink)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (!MacScreen.HasAccess()) throw new InvalidOperationException("Yaparr may not record the screen yet. Allow it under System Settings, Privacy & Security, Screen Recording, then start sharing again (Yaparr may need to be opened again for it to count).");
        _macWindow = o.WindowHandle!.Value;
        _macFps = Math.Max(1, o.Fps);
        _macFirst = MacWindows.Picture(_macWindow) ?? throw new InvalidOperationException("That window is not open any more, or Yaparr may not copy it.");
        // Even sizes: the picture is scaled to even ones anyway, and a plain-pixel source of odd ones is fine, but it is kept as the window gave it.
        (_macWidth, _macHeight) = (_macFirst.Value.Width, _macFirst.Value.Height);
        _x11Format = AVPixelFormat.AV_PIX_FMT_BGR0;
        string args = $"video_size={_macWidth}x{_macHeight}:pix_fmt={(int)_x11Format}:time_base=1/1000000:pixel_aspect=1/1";
        AVFilterContext* source = null;
        Check(ffmpeg.avfilter_graph_create_filter(&source, ffmpeg.avfilter_get_by_name("buffer"), "in", args, null, _graph), "creating the start of the capture graph");
        _x11Source = source;
        var inputs = ffmpeg.avfilter_inout_alloc();
        var outputs = ffmpeg.avfilter_inout_alloc();
        outputs->name = ffmpeg.av_strdup("in");
        outputs->filter_ctx = source;
        outputs->pad_idx = 0;
        outputs->next = null;
        inputs->name = ffmpeg.av_strdup("out");
        inputs->filter_ctx = sink;
        inputs->pad_idx = 0;
        inputs->next = null;
        int parsed = ffmpeg.avfilter_graph_parse_ptr(_graph, X11Scale(o), &inputs, &outputs, null);
        ffmpeg.avfilter_inout_free(&inputs);
        ffmpeg.avfilter_inout_free(&outputs);
        Check(parsed, "building the capture graph");
        Check(ffmpeg.avfilter_graph_config(_graph, null), "starting the capture");
    }

    // The thread of a Mac window share: asks for a picture of the window at the share's frame rate, puts it through the graph and keeps the newest. It ends
    // when the window is gone or has another size (the share then starts again at the new size, as on X11).
    private void PullMacWindow()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var raw = ffmpeg.av_frame_alloc();
        var frame = ffmpeg.av_frame_alloc();
        var clock = Stopwatch.StartNew();
        long next = 0;
        try
        {
            var picture = _macFirst;
            _macFirst = null;
            while (!_stop)
            {
                picture ??= MacWindows.Picture(_macWindow);
                if (picture is not { } p) { Finish("The capture ended (the window was closed, or may not be copied any more)."); return; }
                if (p.Width != _macWidth || p.Height != _macHeight) { Finish("The capture ended (the window changed size)."); return; }
                fixed (byte* pixels = p.Pixels)
                {
                    raw->format = (int)_x11Format;
                    raw->width = _macWidth;
                    raw->height = _macHeight;
                    raw->data[0] = pixels;
                    raw->linesize[0] = p.RowBytes;
                    raw->pts = clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency;
                    int added = ffmpeg.av_buffersrc_add_frame_flags(_x11Source, raw, BuffersrcKeepRef);
                    raw->data[0] = null;
                    ffmpeg.av_frame_unref(raw);
                    if (added < 0) { Finish("The capture stopped: " + Error(added)); return; }
                }
                picture = null;
                if (!Drain(frame)) return;
                next += 1000 / _macFps;
                long wait = next - clock.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait); else if (wait < -1000) next = clock.ElapsedMilliseconds;
            }
        }
        finally
        {
            var r = raw; ffmpeg.av_frame_free(&r);
            var f = frame; ffmpeg.av_frame_free(&f);
        }
    }

    // ---- X11

    private static string X11Input(ScreenOptions o)
        => o.WindowHandle != null ? o.X11Display! : $"{o.X11Display}+{(o.Display?.X ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)},{(o.Display?.Y ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    // The filter chain after the grabber, the same text the command line uses (FfmpegArgs.CaptureX11): scale to fit the box (never up, the shape kept, even numbers), NV12.
    private static string X11Scale(ScreenOptions o) => $"scale='min({o.MaxWidth},iw)':'min({o.MaxHeight},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,format=nv12";

    // A Mac screen is named "Capture screen N" and no sound is taken from the device ("none" after the colon).
    private static string MacInput(ScreenOptions o) => $"Capture screen {MacScreenNumber(o)}:none";

    private static int MacScreenNumber(ScreenOptions o) => OperatingSystem.IsMacOS() ? MacScreen.NumberOf(o.Display) : 0;

    private static bool MacHasAccess() => !OperatingSystem.IsMacOS() || MacScreen.HasAccess();

    private static string MacGraphText(ScreenOptions o)
        => $"avfoundation -framerate {o.Fps} -capture_cursor {(o.ShowCursor ? 1 : 0)} -pixel_format bgr0 -i \"{MacInput(o)}\"  ->  {X11Scale(o)}";

    private static string X11GraphText(ScreenOptions o)
    {
        if (o.WindowHandle == null && o.Display == null) throw new ArgumentException("Choose a monitor or a window to share.", nameof(o));
        string window = o.WindowHandle is { } w ? $" -window_id 0x{w.ToString("X", System.Globalization.CultureInfo.InvariantCulture)}" : o.Display is { Width: > 0, Height: > 0 } d ? $" -video_size {d.Width}x{d.Height}" : "";
        return $"x11grab -framerate {o.Fps} -draw_mouse {(o.ShowCursor ? 1 : 0)}{window} -i {X11Input(o)}  ->  {X11Scale(o)}";
    }

    // Opens the screen grabber with the options of the command line, and makes the graph its pictures go through.
    private void BuildX11(ScreenOptions o, AVFilterContext* sink, bool mac = false)
    {
        ffmpeg.avdevice_register_all();
        var format = ffmpeg.av_find_input_format(mac ? "avfoundation" : "x11grab");
        if (format == null) throw new PlatformNotSupportedException(mac ? "These FFmpeg libraries cannot copy a Mac screen (no avfoundation)." : "These FFmpeg libraries cannot copy an X11 screen (no x11grab).");
        if (mac && !MacHasAccess()) throw new InvalidOperationException("Yaparr may not record the screen yet. Allow it under System Settings, Privacy & Security, Screen Recording, then start sharing again (Yaparr may need to be opened again for it to count).");
        AVDictionary* options = null;
        var c = System.Globalization.CultureInfo.InvariantCulture;
        ffmpeg.av_dict_set(&options, "framerate", o.Fps.ToString(c), 0);
        if (mac)
        {
            ffmpeg.av_dict_set(&options, "pixel_format", "bgr0", 0);
            ffmpeg.av_dict_set(&options, "capture_cursor", o.ShowCursor ? "1" : "0", 0);
        }
        else ffmpeg.av_dict_set(&options, "draw_mouse", o.ShowCursor ? "1" : "0", 0);
        if (mac) { }
        else if (o.WindowHandle is { } window) ffmpeg.av_dict_set(&options, "window_id", "0x" + window.ToString("X", c), 0);   // the window keeps the size it had when sharing began
        else if (o.Display is { Width: > 0, Height: > 0 } shown) ffmpeg.av_dict_set(&options, "video_size", $"{shown.Width}x{shown.Height}", 0);
        AVFormatContext* context = null;
        int opened = ffmpeg.avformat_open_input(&context, mac ? MacInput(o) : X11Input(o), format, &options);
        ffmpeg.av_dict_free(&options);
        Check(opened, mac ? "opening the Mac screen" : "opening the X11 screen");
        _x11 = context;
        if (context->nb_streams < 1) throw new InvalidOperationException("The X11 screen gave no picture.");
        var parameters = context->streams[0]->codecpar;
        (_x11Width, _x11Height, _x11Format) = (parameters->width, parameters->height, (AVPixelFormat)parameters->format);
        var timeBase = context->streams[0]->time_base;
        string args = $"video_size={_x11Width}x{_x11Height}:pix_fmt={(int)_x11Format}:time_base={timeBase.num}/{timeBase.den}:pixel_aspect=1/1";
        AVFilterContext* source = null;
        Check(ffmpeg.avfilter_graph_create_filter(&source, ffmpeg.avfilter_get_by_name("buffer"), "in", args, null, _graph), "creating the start of the capture graph");
        _x11Source = source;
        var inputs = ffmpeg.avfilter_inout_alloc();
        var outputs = ffmpeg.avfilter_inout_alloc();
        outputs->name = ffmpeg.av_strdup("in");
        outputs->filter_ctx = source;
        outputs->pad_idx = 0;
        outputs->next = null;
        inputs->name = ffmpeg.av_strdup("out");
        inputs->filter_ctx = sink;
        inputs->pad_idx = 0;
        inputs->next = null;
        int parsed = ffmpeg.avfilter_graph_parse_ptr(_graph, X11Scale(o), &inputs, &outputs, null);
        ffmpeg.avfilter_inout_free(&inputs);
        ffmpeg.avfilter_inout_free(&outputs);
        Check(parsed, "building the capture graph");
        Check(ffmpeg.avfilter_graph_config(_graph, null), "starting the capture");
    }

    // The thread of an X11 share: reads a picture from the grabber (which waits for the next frame time), puts it through the graph and keeps the newest.
    private void PullX11()
    {
        var packet = ffmpeg.av_packet_alloc();
        var raw = ffmpeg.av_frame_alloc();
        var frame = ffmpeg.av_frame_alloc();
        try
        {
            int rowBytes = ffmpeg.av_image_get_linesize(_x11Format, _x11Width, 0);
            while (!_stop)
            {
                int result = ffmpeg.av_read_frame(_x11, packet);
                if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { Interlocked.Increment(ref _emptyPolls); Thread.Sleep(1); continue; }
                if (result < 0) { Finish("The capture ended (the window was closed or changed size, or the screen is no longer there)."); return; }
                if (packet->stream_index != 0 || packet->size < rowBytes * _x11Height) { ffmpeg.av_packet_unref(packet); continue; }
                // The grabber's bytes are one picture of plain pixels: wrapped in a frame that owns nothing, and copied by the graph's source as it takes it in.
                raw->format = (int)_x11Format;
                raw->width = _x11Width;
                raw->height = _x11Height;
                raw->data[0] = packet->data;
                raw->linesize[0] = rowBytes;
                raw->pts = packet->pts;
                int added = ffmpeg.av_buffersrc_add_frame_flags(_x11Source, raw, BuffersrcKeepRef);
                raw->data[0] = null;
                ffmpeg.av_frame_unref(raw);
                ffmpeg.av_packet_unref(packet);
                if (added < 0) { Finish("The capture stopped: " + Error(added)); return; }
                while (!_stop)
                {
                    result = ffmpeg.av_buffersink_get_frame(_sink, frame);
                    if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) break;
                    if (result < 0) { Finish("The capture stopped: " + Error(result)); return; }
                    if (frame->format != (int)AVPixelFormat.AV_PIX_FMT_NV12) { ffmpeg.av_frame_unref(frame); Finish("The capture gave pictures that are not NV12."); return; }
                    long at = Stopwatch.GetTimestamp();
                    lock (_gate)
                    {
                        if (_newest != null) { var old = _newest; ffmpeg.av_frame_free(&old); }
                        _newest = ffmpeg.av_frame_clone(frame);
                        _newestSeq++;
                        _newestAt = at;
                        if (Width == 0) { Width = frame->width; Height = frame->height; }
                    }
                    ffmpeg.av_frame_unref(frame);
                    Interlocked.Increment(ref _pictures);
                    _first.TrySetResult();
                }
            }
        }
        finally
        {
            var p = packet; ffmpeg.av_packet_free(&p);
            var r = raw; ffmpeg.av_frame_free(&r);
            var f = frame; ffmpeg.av_frame_free(&f);
        }
    }

    private static string Error(int result)
    {
        byte* buffer = stackalloc byte[256];
        ffmpeg.av_strerror(result, buffer, 256);
        return Marshal.PtrToStringAnsi((IntPtr)buffer) ?? "error " + result;
    }

    private static void Check(int result, string what)
    {
        if (result >= 0) return;
        byte* buffer = stackalloc byte[256];
        ffmpeg.av_strerror(result, buffer, 256);
        throw new InvalidOperationException($"{what} failed: {Marshal.PtrToStringAnsi((IntPtr)buffer)}");
    }

    /// <summary>Waits for the first picture, which says what size the pictures are.</summary>
    public Task WaitForFirstAsync(TimeSpan limit, CancellationToken ct) => _first.Task.WaitAsync(limit, ct);

    // The thread that asks the graph for pictures. The capture answers "try again" while there is nothing new, so this waits a moment and asks again.
    private void Pull()
    {
        var frame = ffmpeg.av_frame_alloc();
        try
        {
            while (!_stop)
            {
                int result = ffmpeg.av_buffersink_get_frame(_sink, frame);
                if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { Interlocked.Increment(ref _emptyPolls); Thread.Sleep(1); continue; }
                if (result == ffmpeg.AVERROR_EOF) { Finish("The capture ended (the window was closed, or the screen is no longer there)."); return; }
                if (result < 0)
                {
                    byte* buffer = stackalloc byte[256];
                    ffmpeg.av_strerror(result, buffer, 256);
                    Finish("The capture stopped: " + Marshal.PtrToStringAnsi((IntPtr)buffer));
                    return;
                }
                var expected = OnCard ? AVPixelFormat.AV_PIX_FMT_D3D11 : AVPixelFormat.AV_PIX_FMT_NV12;
                if (frame->format != (int)expected) { ffmpeg.av_frame_unref(frame); Finish($"The capture gave pictures that are not {(OnCard ? "on the graphics card" : "NV12")}."); return; }
                long at = Stopwatch.GetTimestamp();
                lock (_gate)
                {
                    if (_newest != null) { var old = _newest; ffmpeg.av_frame_free(&old); }
                    _newest = ffmpeg.av_frame_clone(frame);
                    _newestSeq++;
                    _newestAt = at;
                    if (Width == 0) { Width = frame->width; Height = frame->height; }
                }
                ffmpeg.av_frame_unref(frame);
                Interlocked.Increment(ref _pictures);
                _first.TrySetResult();
            }
        }
        finally { var f = frame; ffmpeg.av_frame_free(&f); }
    }

    private void Finish(string why)
    {
        lock (_gate) _ended = why;
        _first.TrySetException(new InvalidOperationException(why));
    }

    /// <summary>Why no more pictures are coming, or null while they are.</summary>
    public string? EndedBecause { get { lock (_gate) return _ended; } }

    /// <summary>
    /// A reference to the newest picture, or null when the capture has none yet. <paramref name="isNew"/>: it has not been taken before (otherwise it is the
    /// last one again), and <paramref name="arrivedAt"/> is when it came (Stopwatch ticks). Dispose it after use; the picture itself is not copied.
    /// </summary>
    public CapturedPicture? TakeNewest(out bool isNew, out long arrivedAt)
    {
        lock (_gate)
        {
            isNew = _newest != null && _newestSeq != _taken;
            _taken = _newestSeq;
            arrivedAt = _newestAt;
            return _newest == null ? null : new CapturedPicture(ffmpeg.av_frame_clone(_newest));
        }
    }

    public void Dispose()
    {
        _stop = true;
        // The thread is inside a call that waits for the next picture (with the capture's dup_frames that is never long). The graph is only freed
        // once the thread has left it: freeing it under a thread that is still using it would crash the program, and a graph left behind costs memory only.
        bool threadGone = _thread == null || !_thread.IsAlive || (!ReferenceEquals(Thread.CurrentThread, _thread) && _thread.Join(5000));
        lock (_gate)
        {
            if (_newest != null) { var f = _newest; ffmpeg.av_frame_free(&f); _newest = null; }
        }
        if (_graph != null && threadGone) { var g = _graph; ffmpeg.avfilter_graph_free(&g); _graph = null; }
        if (_cameraDecoder != null && threadGone) { var d = _cameraDecoder; ffmpeg.avcodec_free_context(&d); _cameraDecoder = null; }
        if (_x11 != null && threadGone) { var x = _x11; ffmpeg.avformat_close_input(&x); _x11 = null; }
        if (_hardwareFrames != null && threadGone) { var h = _hardwareFrames; ffmpeg.av_buffer_unref(&h); _hardwareFrames = null; }
        if (_timerRaised) { _timerRaised = false; timeEndPeriod(1); }
        _first.TrySetCanceled();
    }
}

/// <summary>One picture from <see cref="InProcessCapture"/>, as NV12 in FFmpeg's own memory: a reference, not a copy. Dispose it when it has been encoded.</summary>
public sealed unsafe class CapturedPicture : IDisposable
{
    internal AVFrame* Frame { get; private set; }

    internal CapturedPicture(AVFrame* frame) => Frame = frame;

    public int Width => Frame->width;
    public int Height => Frame->height;

    /// <summary>Another reference to the same picture (not a copy of its pixels), to be disposed on its own.</summary>
    public CapturedPicture Clone() => new(ffmpeg.av_frame_clone(Frame));

    /// <summary>
    /// Whether this is the picture <paramref name="other"/> is. The capture repeats a picture while the screen does not change: on the graphics card the very
    /// same one, and copied to memory a new one with the same bytes. Another picture on the card is taken to differ (it cannot be read from here).
    /// </summary>
    public bool SameAs(CapturedPicture other)
    {
        AVFrame* a = Frame, b = other.Frame;
        if (a->width != b->width || a->height != b->height) return false;
        if (a->data[0] == b->data[0] && a->data[1] == b->data[1]) return true;
        if (a->hw_frames_ctx != null || b->hw_frames_ctx != null) return false;
        // NV12: a plane of brightness, then one of colour at half the height.
        for (uint plane = 0; plane < 2; plane++)
            for (int y = 0, rows = plane == 0 ? a->height : a->height / 2; y < rows; y++)
                if (!new ReadOnlySpan<byte>(a->data[plane] + y * a->linesize[plane], a->width)
                        .SequenceEqual(new ReadOnlySpan<byte>(b->data[plane] + y * b->linesize[plane], b->width))) return false;
        return true;
    }

    public void Dispose()
    {
        if (Frame == null) return;
        var f = Frame;
        ffmpeg.av_frame_free(&f);
        Frame = null;
    }
}
