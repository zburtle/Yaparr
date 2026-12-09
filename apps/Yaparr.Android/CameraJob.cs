using System.Threading.Channels;
using Android.Content;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Media;
using Android.Opengl;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Yaparr.AppCore;
using Yaparr.Chat;
using Size = Android.Util.Size;

namespace Yaparr.AndroidApp;

/// <summary>
/// The phone's camera in a video call. Camera2 gives the pictures as the sensor sees them (on its side, for a phone held upright), so they go into an OpenGL
/// texture (<see cref="SurfaceTexture"/>) and are drawn, turned the way the phone is held, onto the input of an H.264 encoder (<see cref="MediaCodec"/>), whose frames go
/// to the room through a <see cref="MediaSource"/> like a shared screen's. The same picture is drawn, mirrored, on the person's own tile when there is one
/// (<see cref="SetPreview"/>). Turning the phone builds the encoder again for the new shape. Android lets an app use the camera only while it is in front, so the
/// camera stops (<see cref="Ended"/>) when the app goes to the background. Dispose it to stop.
/// </summary>
internal sealed class CameraJob : IDisposable
{
    private const string Mime = "video/avc";

    private readonly Context _context;
    private readonly MediaSource _source;
    private readonly int _maxLongSide, _fps, _kbps;
    private readonly bool _front;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<(byte[] Frame, bool IsKey)> _queue = Channel.CreateBounded<(byte[], bool)>(new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = true });
    private readonly object _gate = new();

    private HandlerThread? _thread;
    private Handler? _handler;
    private CameraDevice? _camera;
    private CameraCaptureSession? _session;
    private SurfaceTexture? _texture;
    private Surface? _cameraSurface;
    private int _sensorDegrees, _rotation = -1;
    private Size? _cameraSize;

    private MediaCodec? _codec;
    private Surface? _encoderSurface;
    private H264FramePacker _packer = new();
    private int _width, _height;
    private Thread? _pump;
    private Task? _send;
    private volatile bool _needKey = true, _stopped;
    private long _frames, _bytes, _lastDrawnNs;

    // OpenGL, on the camera's thread.
    private EGLDisplay? _egl;
    private EGLContext? _eglContext;
    private EGLConfig? _eglConfig;
    private EGLSurface? _encoderEgl, _previewEgl;
    private Surface? _preview;
    private int _program, _textureId, _uPos, _uTex, _aPos, _aTex;
    private readonly float[] _texMatrix = new float[16];
    private readonly float[] _posMatrix = new float[16];

    /// <summary>The camera stopped, with the reason (null when it was asked for). Raised on another thread.</summary>
    public event Action<string?>? Ended;

    /// <param name="front">The camera on the screen's side (the one for calls); the back one otherwise.</param>
    public CameraJob(Context context, MediaSource source, bool front = true, int maxLongSide = 1280, int fps = 24, int kbps = 1200)
    {
        _context = context;
        _source = source;
        _front = front;
        _maxLongSide = maxLongSide;
        _fps = fps;
        _kbps = kbps;
        _source.KeyFrameRequested += () => _needKey = true;
    }

    public MediaSource Source => _source;
    public long Frames => Interlocked.Read(ref _frames);
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>The size of the picture being sent (upright), once the camera has started.</summary>
    public (int Width, int Height) Size => (_width, _height);

    /// <summary>Opens the camera. The camera permission must have been granted. Throws <see cref="InvalidOperationException"/> when there is no camera to use.</summary>
    public void Start()
    {
        var manager = (CameraManager?)_context.GetSystemService(Context.CameraService) ?? throw new InvalidOperationException("This phone has no camera.");
        string id = PickCamera(manager) ?? throw new InvalidOperationException("This phone has no camera.");
        var characteristics = manager.GetCameraCharacteristics(id);
        _sensorDegrees = (characteristics.Get(CameraCharacteristics.SensorOrientation) as Java.Lang.Integer)?.IntValue() ?? 0;
        var map = characteristics.Get(CameraCharacteristics.ScalerStreamConfigurationMap) as Android.Hardware.Camera2.Params.StreamConfigurationMap
                  ?? throw new InvalidOperationException("The camera says nothing about its picture sizes.");
        _cameraSize = PickSize(map.GetOutputSizes(Java.Lang.Class.FromType(typeof(SurfaceTexture))) ?? [], _maxLongSide);

        _thread = new HandlerThread("camera");
        _thread.Start();
        _handler = new Handler(_thread.Looper!);
        _send = Task.Run(() => SendLoopAsync(_cts.Token));
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "camera encoder" };
        _handler.Post(() =>
        {
            try
            {
                SetUpGl();
                Rebuild(CurrentRotation());
                _pump.Start();
                manager.OpenCamera(id, new DeviceCallback(this), _handler);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Java.Lang.Exception or CameraAccessException)
            {
                Fail("The camera would not start: " + ex.Message);
            }
        });
    }

    private string? PickCamera(CameraManager manager)
    {
        var ids = manager.GetCameraIdList();
        string? any = null;
        foreach (var id in ids)
        {
            any ??= id;
            var facing = (manager.GetCameraCharacteristics(id).Get(CameraCharacteristics.LensFacing) as Java.Lang.Integer)?.IntValue();
            if (facing == (int)(_front ? LensFacing.Front : LensFacing.Back)) return id;
        }
        return any;
    }

    /// <summary>
    /// The camera size to ask for: the biggest of the camera's sizes whose long side fits <paramref name="maxLongSide"/>, the wide ones (16:9) first; the smallest
    /// there is when none fits.
    /// </summary>
    internal static Size PickSize(IReadOnlyList<Size> sizes, int maxLongSide)
    {
        if (sizes.Count == 0) return new Size(640, 480);
        var fitting = sizes.Where(s => Math.Max(s.Width, s.Height) <= maxLongSide).ToList();
        if (fitting.Count == 0) return sizes.OrderBy(s => s.Width * s.Height).First();
        var wide = fitting.Where(s => Math.Abs((double)Math.Max(s.Width, s.Height) / Math.Min(s.Width, s.Height) - 16.0 / 9) < 0.02).ToList();
        return (wide.Count > 0 ? wide : fitting).OrderByDescending(s => s.Width * s.Height).First();
    }

    // How far to turn the camera's picture so that it is upright for the way the phone is held (Android's own formula for the camera's orientation).
    private int CurrentRotation()
    {
        var window = _context.GetSystemService(Context.WindowService) as IWindowManager;
#pragma warning disable CA1422 // Display.Rotation from the window manager: the way the screen is turned, on every version
        int device = (window?.DefaultDisplay?.Rotation ?? SurfaceOrientation.Rotation0) switch
#pragma warning restore CA1422
        {
            SurfaceOrientation.Rotation90 => 90, SurfaceOrientation.Rotation180 => 180, SurfaceOrientation.Rotation270 => 270, _ => 0,
        };
        return _front ? (_sensorDegrees + device) % 360 : (_sensorDegrees - device + 360) % 360;
    }

    // ---- the camera ----

    private sealed class DeviceCallback(CameraJob job) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera) => job.Opened(camera);
        public override void OnDisconnected(CameraDevice camera) { camera.Close(); job.Fail("The camera stopped: another app took it, or Yaparr went to the background."); }
        public override void OnError(CameraDevice camera, [GeneratedEnum] CameraError error) { camera.Close(); job.Fail($"The camera stopped ({error})."); }
    }

    private sealed class SessionCallback(CameraJob job) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session) => job.Configured(session);
        public override void OnConfigureFailed(CameraCaptureSession session) => job.Fail("The camera would not start its pictures.");
    }

    private void Opened(CameraDevice camera)
    {
        if (_stopped) { camera.Close(); return; }
        _camera = camera;
        try
        {
#pragma warning disable CA1422 // the list form of CreateCaptureSession: the one there is on Android 7 and 8 too
            camera.CreateCaptureSession(new List<Surface> { _cameraSurface! }, new SessionCallback(this), _handler);
#pragma warning restore CA1422
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.IllegalStateException or Java.Lang.IllegalArgumentException)
        {
            Fail("The camera would not start: " + ex.Message);
        }
    }

    private void Configured(CameraCaptureSession session)
    {
        if (_stopped || _camera == null) { session.Close(); return; }
        _session = session;
        try
        {
            var request = _camera.CreateCaptureRequest(CameraTemplate.Record);
            request.AddTarget(_cameraSurface!);
            session.SetRepeatingRequest(request.Build(), null, _handler);
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.IllegalStateException or Java.Lang.IllegalArgumentException)
        {
            Fail("The camera would not start: " + ex.Message);
        }
    }

    // ---- OpenGL: the camera's picture, turned, onto the encoder and the preview ----

    private const string VertexShader = """
        uniform mat4 uPos;
        uniform mat4 uTex;
        attribute vec4 aPos;
        attribute vec4 aTex;
        varying vec2 vTex;
        void main() { gl_Position = uPos * aPos; vTex = (uTex * aTex).xy; }
        """;

    private const string FragmentShader = """
        #extension GL_OES_EGL_image_external : require
        precision mediump float;
        varying vec2 vTex;
        uniform samplerExternalOES sTex;
        void main() { gl_FragColor = texture2D(sTex, vTex); }
        """;

    private static readonly float[] Corners = { -1, -1, 1, -1, -1, 1, 1, 1 };
    private static readonly float[] TexCorners = { 0, 0, 1, 0, 0, 1, 1, 1 };
    private Java.Nio.FloatBuffer? _cornerBuffer, _texBuffer;

    private void SetUpGl()
    {
        _egl = EGL14.EglGetDisplay(EGL14.EglDefaultDisplay);
        var version = new int[2];
        if (_egl == null || !EGL14.EglInitialize(_egl, version, 0, version, 1)) throw new InvalidOperationException("OpenGL would not start.");
        int[] attributes = { EGL14.EglRedSize, 8, EGL14.EglGreenSize, 8, EGL14.EglBlueSize, 8, EGL14.EglAlphaSize, 8,
                             EGL14.EglRenderableType, EGL14.EglOpenglEs2Bit, EglRecordableAndroid, 1, EGL14.EglNone };
        var configs = new EGLConfig[1];
        var count = new int[1];
        if (!EGL14.EglChooseConfig(_egl, attributes, 0, configs, 0, 1, count, 0) || count[0] == 0) throw new InvalidOperationException("OpenGL has no way to draw for the encoder.");
        _eglConfig = configs[0];
        _eglContext = EGL14.EglCreateContext(_egl, _eglConfig, EGL14.EglNoContext, new[] { EGL14.EglContextClientVersion, 2, EGL14.EglNone }, 0);
        // A tiny surface of its own, so the context can be current before there is an encoder.
        var pbuffer = EGL14.EglCreatePbufferSurface(_egl, _eglConfig, new[] { EGL14.EglWidth, 1, EGL14.EglHeight, 1, EGL14.EglNone }, 0);
        EGL14.EglMakeCurrent(_egl, pbuffer, pbuffer, _eglContext);

        _program = Link(VertexShader, FragmentShader);
        _uPos = GLES20.GlGetUniformLocation(_program, "uPos");
        _uTex = GLES20.GlGetUniformLocation(_program, "uTex");
        _aPos = GLES20.GlGetAttribLocation(_program, "aPos");
        _aTex = GLES20.GlGetAttribLocation(_program, "aTex");
        _cornerBuffer = Floats(Corners);
        _texBuffer = Floats(TexCorners);

        var ids = new int[1];
        GLES20.GlGenTextures(1, ids, 0);
        _textureId = ids[0];
        GLES20.GlBindTexture(GLES11Ext.GlTextureExternalOes, _textureId);
        GLES20.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES20.GlTextureMinFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES20.GlTextureMagFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES20.GlTextureWrapS, GLES20.GlClampToEdge);
        GLES20.GlTexParameteri(GLES11Ext.GlTextureExternalOes, GLES20.GlTextureWrapT, GLES20.GlClampToEdge);

        _texture = new SurfaceTexture(_textureId);
        _texture.SetDefaultBufferSize(_cameraSize!.Width, _cameraSize.Height);
        _texture.SetOnFrameAvailableListener(new FrameListener(this), _handler);
        _cameraSurface = new Surface(_texture);
    }

    private const int EglRecordableAndroid = 0x3142;   // EGL_RECORDABLE_ANDROID: a surface an encoder can read (named in EGLExt from Android 8 only, there since 4.3)

    private static Java.Nio.FloatBuffer Floats(float[] values)
    {
        var buffer = Java.Nio.ByteBuffer.AllocateDirect(values.Length * 4).Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsFloatBuffer()!;
        buffer.Put(values);
        buffer.Position(0);
        return buffer;
    }

    private static int Link(string vertex, string fragment)
    {
        int Compile(int kind, string source)
        {
            int shader = GLES20.GlCreateShader(kind);
            GLES20.GlShaderSource(shader, source);
            GLES20.GlCompileShader(shader);
            var ok = new int[1];
            GLES20.GlGetShaderiv(shader, GLES20.GlCompileStatus, ok, 0);
            if (ok[0] == 0) throw new InvalidOperationException("A shader did not compile: " + GLES20.GlGetShaderInfoLog(shader));
            return shader;
        }
        int program = GLES20.GlCreateProgram();
        GLES20.GlAttachShader(program, Compile(GLES20.GlVertexShader, vertex));
        GLES20.GlAttachShader(program, Compile(GLES20.GlFragmentShader, fragment));
        GLES20.GlLinkProgram(program);
        var linked = new int[1];
        GLES20.GlGetProgramiv(program, GLES20.GlLinkStatus, linked, 0);
        if (linked[0] == 0) throw new InvalidOperationException("The shaders did not link: " + GLES20.GlGetProgramInfoLog(program));
        return program;
    }

    private sealed class FrameListener(CameraJob job) : Java.Lang.Object, SurfaceTexture.IOnFrameAvailableListener
    {
        public void OnFrameAvailable(SurfaceTexture? surfaceTexture) => job.FrameArrived();
    }

    private long _nextRotationCheck;

    // On the camera's thread: a new picture from the camera. It is drawn onto the encoder (at most at the call's frame rate) and the preview.
    private void FrameArrived()
    {
        if (_stopped || _texture == null || _egl == null) return;
        try
        {
            _texture.UpdateTexImage();
            _texture.GetTransformMatrix(_texMatrix);
            long now = _texture.Timestamp;
            long tick = System.Environment.TickCount64;
            if (tick >= _nextRotationCheck)
            {
                _nextRotationCheck = tick + 500;
                int rotation = CurrentRotation();
                if (rotation != _rotation) Rebuild(rotation);
            }
            if (_encoderEgl != null && now - _lastDrawnNs >= 1_000_000_000L / _fps * 9 / 10)
            {
                _lastDrawnNs = now;
                if (_needKey) RequestKeyFrame();
                Draw(_encoderEgl, _width, _height, mirror: false, fit: false);
                EGLExt.EglPresentationTimeANDROID(_egl, _encoderEgl, now);
                EGL14.EglSwapBuffers(_egl, _encoderEgl);
            }
            if (_previewEgl != null)
            {
                var size = new int[2];
                EGL14.EglQuerySurface(_egl, _previewEgl, EGL14.EglWidth, size, 0);
                EGL14.EglQuerySurface(_egl, _previewEgl, EGL14.EglHeight, size, 1);
                Draw(_previewEgl, size[0], size[1], mirror: _front, fit: true);
                EGL14.EglSwapBuffers(_egl, _previewEgl);
            }
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or InvalidOperationException)
        {
            Fail("The camera's picture stopped: " + ex.Message);
        }
    }

    // Draws the newest picture onto one surface: turned upright, mirrored for your own view, and (for the view) kept in shape inside it.
    private void Draw(EGLSurface target, int width, int height, bool mirror, bool fit)
    {
        EGL14.EglMakeCurrent(_egl, target, target, _eglContext);
        int x = 0, y = 0, w = width, h = height;
        if (fit && _width > 0 && _height > 0)
        {
            double scale = Math.Min((double)width / _width, (double)height / _height);
            w = (int)(_width * scale); h = (int)(_height * scale);
            x = (width - w) / 2; y = (height - h) / 2;
        }
        GLES20.GlViewport(0, 0, width, height);
        GLES20.GlClearColor(0, 0, 0, 1);
        GLES20.GlClear(GLES20.GlColorBufferBit);
        GLES20.GlViewport(x, y, w, h);
        GLES20.GlUseProgram(_program);
        Android.Opengl.Matrix.SetIdentityM(_posMatrix, 0);
        // A turn of the picture clockwise is a turn of the corners the other way in OpenGL's terms (counter-clockwise is positive).
        Android.Opengl.Matrix.RotateM(_posMatrix, 0, -_rotation, 0, 0, 1);
        if (mirror) Android.Opengl.Matrix.ScaleM(_posMatrix, 0, -1, 1, 1);
        GLES20.GlUniformMatrix4fv(_uPos, 1, false, _posMatrix, 0);
        GLES20.GlUniformMatrix4fv(_uTex, 1, false, _texMatrix, 0);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlBindTexture(GLES11Ext.GlTextureExternalOes, _textureId);
        GLES20.GlEnableVertexAttribArray(_aPos);
        GLES20.GlVertexAttribPointer(_aPos, 2, GLES20.GlFloat, false, 0, _cornerBuffer);
        GLES20.GlEnableVertexAttribArray(_aTex);
        GLES20.GlVertexAttribPointer(_aTex, 2, GLES20.GlFloat, false, 0, _texBuffer);
        GLES20.GlDrawArrays(GLES20.GlTriangleStrip, 0, 4);
    }

    /// <summary>Draws your own picture on <paramref name="surface"/> as well (mirrored, like a mirror), or stops drawing it with null.</summary>
    public void SetPreview(Surface? surface)
    {
        _handler?.Post(() =>
        {
            if (_previewEgl != null && _egl != null) { EGL14.EglDestroySurface(_egl, _previewEgl); _previewEgl = null; }
            _preview = surface;
            if (surface != null && _egl != null && !_stopped)
            {
                try { _previewEgl = EGL14.EglCreateWindowSurface(_egl, _eglConfig, surface, new[] { EGL14.EglNone }, 0); }
                catch (Java.Lang.Exception ex) { Android.Util.Log.Warn("Yaparr", "camera preview: " + ex.Message); }
            }
        });
    }

    // ---- the encoder ----

    // A new encoder for the picture turned by this much (the shape changes when the phone is turned), and the drawing moved onto it. On the camera's thread.
    private void Rebuild(int rotation)
    {
        _rotation = rotation;
        var size = _cameraSize!;
        bool sideways = rotation is 90 or 270;
        int w = (sideways ? size.Height : size.Width) & ~1, h = (sideways ? size.Width : size.Height) & ~1;
        MediaCodec? old; Surface? oldSurface;
        lock (_gate) { old = _codec; oldSurface = _encoderSurface; }
        if (_encoderEgl != null) { EGL14.EglDestroySurface(_egl, _encoderEgl); _encoderEgl = null; }
        OpenEncoder(w, h);
        _encoderEgl = EGL14.EglCreateWindowSurface(_egl, _eglConfig, _encoderSurface, new[] { EGL14.EglNone }, 0);
        try { old?.Stop(); } catch (Exception ex) when (ex is Java.Lang.IllegalStateException or InvalidOperationException) { }
        old?.Release();
        oldSurface?.Release();
    }

    private void OpenEncoder(int width, int height)
    {
        Exception? last = null;
        foreach (bool extras in new[] { true, false })
        {
            var codec = MediaCodec.CreateEncoderByType(Mime)!;
            try
            {
                using var format = MediaFormat.CreateVideoFormat(Mime, width, height);
                format.SetInteger(MediaFormat.KeyColorFormat, (int)MediaCodecCapabilities.Formatsurface);
                format.SetInteger(MediaFormat.KeyBitRate, _kbps * 1000);
                format.SetInteger(MediaFormat.KeyFrameRate, _fps);
                format.SetInteger(MediaFormat.KeyIFrameInterval, 2);
                if (extras)
                {
                    format.SetInteger(MediaFormat.KeyBitrateMode, (int)BitrateMode.Vbr);
                    if (OperatingSystem.IsAndroidVersionAtLeast(29)) format.SetInteger(MediaFormat.KeyPrependHeaderToSyncFrames, 1);
                }
                codec.Configure(format, null, null, MediaCodecConfigFlags.Encode);
                var surface = codec.CreateInputSurface()!;
                codec.Start();
                lock (_gate)
                {
                    _codec = codec;
                    _encoderSurface = surface;
                    _packer = new H264FramePacker();
                    _width = width; _height = height;
                }
                _needKey = true;
                return;
            }
            catch (Exception ex) when (ex is Java.Lang.IllegalArgumentException or Java.Lang.IllegalStateException or MediaCodec.CodecException)
            {
                last = ex;
                codec.Release();
            }
        }
        throw new InvalidOperationException("The phone's video encoder would not start" + (last?.Message is { Length: > 0 } m ? ": " + m : "."), last);
    }

    private void RequestKeyFrame()
    {
        _needKey = false;
        try
        {
            using var bundle = new Bundle();
            bundle.PutInt(MediaCodec.ParameterKeyRequestSyncFrame, 0);
            lock (_gate) _codec?.SetParameters(bundle);
        }
        catch (Exception ex) when (ex is Java.Lang.IllegalStateException or Java.Lang.IllegalArgumentException) { }
    }

    private void PumpLoop()
    {
        var info = new MediaCodec.BufferInfo();
        while (!_stopped)
        {
            MediaCodec? codec; H264FramePacker packer;
            lock (_gate) { codec = _codec; packer = _packer; }
            if (codec == null) { Thread.Sleep(20); continue; }
            try
            {
                int index = codec.DequeueOutputBuffer(info, 100_000);
                if (index < 0) continue;
                byte[]? data = null;
                if (info.Size > 0)
                {
                    var buffer = codec.GetOutputBuffer(index)!;
                    buffer.Position(info.Offset);
                    buffer.Limit(info.Offset + info.Size);
                    data = new byte[info.Size];
                    buffer.Get(data);
                }
                var flags = info.Flags;
                codec.ReleaseOutputBuffer(index, false);
                if (data == null) continue;
                if ((flags & MediaCodecBufferFlags.CodecConfig) != 0) { packer.SetConfig(data); continue; }
                Offer(packer, data, (flags & MediaCodecBufferFlags.KeyFrame) != 0);
            }
            catch (Exception ex) when (!_stopped && ex is Java.Lang.IllegalStateException or MediaCodec.CodecException)
            {
                // The encoder was swapped for one of the new shape while this waited on it: go on with the new one.
                lock (_gate) if (_codec != codec) continue;
                Fail("The encoder stopped: " + ex.Message);
                return;
            }
        }
    }

    // ---- sending: the same as a screen share from the phone (see ScreenShareJob) ----

    private bool _waitingForKey = true;

    private void Offer(H264FramePacker packer, byte[] encoded, bool isKey)
    {
        var frame = packer.Pack(encoded, isKey);
        if (frame == null) { _needKey = true; return; }
        if (_waitingForKey && !isKey) return;
        if (isKey)
        {
            while (_queue.Reader.TryRead(out _)) { }
            _waitingForKey = false;
        }
        if (!_queue.Writer.TryWrite((frame, isKey)))
        {
            _waitingForKey = true;
            _needKey = true;
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (frame, isKey) in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try { await _source.SendFrameAsync(frame, isKey, ct).ConfigureAwait(false); }
                catch (ArgumentException) { _needKey = true; continue; }
                Interlocked.Increment(ref _frames);
                Interlocked.Add(ref _bytes, frame.Length);
            }
        }
        catch (System.OperationCanceledException) { }
        catch (Exception ex) when (!_stopped) { Fail("Sending the picture stopped: " + ex.Message); }
    }

    // ---- stopping ----

    private int _ended, _disposed;

    private void Fail(string? reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        Ended?.Invoke(reason);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopped = true;
        _cts.Cancel();
        _queue.Writer.TryComplete();
        var done = new ManualResetEventSlim();
        // The camera, OpenGL and the encoder belong to the camera's thread: they are let go there, and the thread ends after.
        if (_handler == null || !_handler.Post(() => { ReleaseOnThread(); done.Set(); })) done.Set();
        done.Wait(2000);
        try { if (_pump?.IsAlive == true) _pump.Join(1000); } catch (ThreadStateException) { }
        MediaCodec? codec; Surface? surface;
        lock (_gate) { codec = _codec; surface = _encoderSurface; _codec = null; _encoderSurface = null; }
        try { codec?.Stop(); } catch (Exception ex) when (ex is Java.Lang.IllegalStateException) { }
        codec?.Release();
        surface?.Release();
        _thread?.QuitSafely();
        _source.Dispose();
        _cts.Dispose();
    }

    private void ReleaseOnThread()
    {
        try { _session?.Close(); } catch (Java.Lang.Exception) { }
        try { _camera?.Close(); } catch (Java.Lang.Exception) { }
        _session = null; _camera = null;
        if (_egl != null)
        {
            if (_encoderEgl != null) EGL14.EglDestroySurface(_egl, _encoderEgl);
            if (_previewEgl != null) EGL14.EglDestroySurface(_egl, _previewEgl);
            _encoderEgl = _previewEgl = null;
            EGL14.EglMakeCurrent(_egl, EGL14.EglNoSurface, EGL14.EglNoSurface, EGL14.EglNoContext);
            if (_eglContext != null) EGL14.EglDestroyContext(_egl, _eglContext);
            EGL14.EglReleaseThread();
            EGL14.EglTerminate(_egl);
            _egl = null;
        }
        _cameraSurface?.Release();
        _texture?.Release();
        _cameraSurface = null; _texture = null;
    }
}
