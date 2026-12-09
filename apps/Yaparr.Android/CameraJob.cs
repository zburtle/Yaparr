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
using CameraDevice = Android.Hardware.Camera2.CameraDevice;
using PersonMask = Yaparr.Screen.PersonMask;
using Size = Android.Util.Size;

namespace Yaparr.AndroidApp;

/// <summary>
/// The phone's camera in a video call. Camera2 gives the pictures as the sensor sees them (on its side, for a phone held upright), so they go into an OpenGL
/// texture (<see cref="SurfaceTexture"/>) and are drawn, turned the way the phone is held, onto the input of an H.264 encoder (<see cref="MediaCodec"/>), whose frames go
/// to the room through a <see cref="MediaSource"/> like a shared screen's. The same picture is drawn, mirrored, on the person's own tile when there is one
/// (<see cref="SetPreview"/>). Turning the phone builds the encoder again for the new shape. Android lets an app use the camera only while it is in front, so the
/// camera stops (<see cref="Ended"/>) when the app goes to the background. Dispose it to stop.
/// <para>
/// With <see cref="BlurBackground"/> on, what is behind the person is blurred on both: the upright picture is also drawn small and blurred on the graphics card,
/// and into a 384x216 picture that is read back for the person model (<see cref="PersonMask"/>, run on the processor once for each picture sent); the last
/// drawing then takes the sharp picture where the person is and the blurred one where they are not.
/// </para>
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
    private EGLSurface? _pbuffer;

    // Background blur, on the camera's thread.
    private volatile bool _blurWanted;
    private PersonMask? _model;
    private bool _modelFailed, _haveMask;
    private int _blurProgram, _bPos, _bTex, _bUp, _bMask, _bSharp, _bBlurred, _bMaskTex, _bAPos, _bATex;
    private int _boxProgram, _xStep, _xTex, _xAPos;
    private readonly int[] _fbo = new int[3], _fboTexture = new int[3];   // the small picture and its twin for blurring, and the model's picture
    private int _maskTexture, _smallW, _smallH, _blurBuiltFor = -1;
    private Java.Nio.ByteBuffer? _readBack, _maskUpload;
    private byte[] _readBytes = [], _maskRows = [];
    private readonly float[] _upMatrix = new float[16], _maskMatrix = new float[16], _modelMatrix = new float[16];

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

    /// <summary>Blur what is behind the person, from the next picture on. Can be changed at any time.</summary>
    public bool BlurBackground { get => _blurWanted; set => _blurWanted = value; }

    /// <summary>Something the person should know that does not stop the camera (background blur could not start). Raised on the camera's thread.</summary>
    public event Action<string>? Note;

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
    private int CurrentDisplayDegrees()
    {
        var window = _context.GetSystemService(Context.WindowService) as IWindowManager;
#pragma warning disable CA1422 // Display.Rotation from the window manager: the way the screen is turned, on every version
        return (window?.DefaultDisplay?.Rotation ?? SurfaceOrientation.Rotation0) switch
#pragma warning restore CA1422
        {
            SurfaceOrientation.Rotation90 => 90, SurfaceOrientation.Rotation180 => 180, SurfaceOrientation.Rotation270 => 270, _ => 0,
        };
    }

    private int CurrentRotation()
    {
        int device = CurrentDisplayDegrees();
        return _front ? (_sensorDegrees + device) % 360 : (_sensorDegrees - device + 360) % 360;
    }

    // How far the drawing itself must turn the picture. The shape of the picture (see Rebuild) follows CurrentRotation, but where the camera's transform matrix already holds the
    // sensor's quarter turn (the camera service puts it into the buffers' transform on many phones, and on the emulator) the matrix does that turn, and turning by the sensor
    // as well put the picture on its side: only the way the phone is held is left for the drawing.
    private int GlTurn
    {
        get
        {
            if (!_matrixTurns) return _rotation;
            int device = CurrentDisplayDegrees();
            return _front ? device % 360 : (360 - device) % 360;
        }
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
        _pbuffer = pbuffer;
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
    private bool _saidTurn;
    private volatile bool _matrixTurns;

    // On the camera's thread: a new picture from the camera. It is drawn onto the encoder (at most at the call's frame rate) and the preview.
    private void FrameArrived()
    {
        if (_stopped || _texture == null || _egl == null) return;
        try
        {
            _texture.UpdateTexImage();
            _texture.GetTransformMatrix(_texMatrix);
            _matrixTurns = Math.Abs(_texMatrix[0]) < 0.5f;   // the picture's x axis does not stay along x: the matrix holds a quarter turn
            if (!_saidTurn)
            {
                // Once, in the phone's log (adb logcat -s Yaparr): what the camera says and how the picture is turned, for when a phone's picture is on its side.
                _saidTurn = true;
                string line = FormattableString.Invariant($"Camera: {(_front ? "front" : "back")}, sensor {_sensorDegrees}, display {CurrentDisplayDegrees()}, turned {_rotation}, texture [{_texMatrix[0]:0.#} {_texMatrix[1]:0.#} {_texMatrix[4]:0.#} {_texMatrix[5]:0.#}]");
                Android.Util.Log.Info("Yaparr", line);
            }
            long now = _texture.Timestamp;
            long tick = System.Environment.TickCount64;
            if (tick >= _nextRotationCheck)
            {
                _nextRotationCheck = tick + 500;
                int rotation = CurrentRotation();
                if (rotation != _rotation) Rebuild(rotation);
            }
            bool send = _encoderEgl != null && now - _lastDrawnNs >= 1_000_000_000L / _fps * 9 / 10;
            if (_blurWanted && !_modelFailed && _width > 0) PrepareBlur(updateMask: send || !_haveMask);
            else _haveMask = false;
            if (send)
            {
                _lastDrawnNs = now;
                if (_needKey) RequestKeyFrame();
                Draw(_encoderEgl!, _width, _height, mirror: false, fit: false);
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
        Android.Opengl.Matrix.SetIdentityM(_posMatrix, 0);
        // The mirror is across the upright picture, so it is applied after the turn (matrices multiply on the right: the last one made acts first). Made the other way round, a
        // picture turned by 90 or 270 degrees (the front camera of a phone held upright) was mirrored top to bottom instead of left to right.
        if (mirror) Android.Opengl.Matrix.ScaleM(_posMatrix, 0, -1, 1, 1);
        // A turn of the picture clockwise is a turn of the corners the other way in OpenGL's terms (counter-clockwise is positive).
        Android.Opengl.Matrix.RotateM(_posMatrix, 0, -GlTurn, 0, 0, 1);
        if (_blurWanted && _haveMask) DrawBlended(_posMatrix);
        else DrawCamera(_posMatrix);
    }

    // The camera's picture, placed by this matrix, with the plain program.
    private void DrawCamera(float[] position)
    {
        GLES20.GlUseProgram(_program);
        GLES20.GlUniformMatrix4fv(_uPos, 1, false, position, 0);
        GLES20.GlUniformMatrix4fv(_uTex, 1, false, _texMatrix, 0);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlBindTexture(GLES11Ext.GlTextureExternalOes, _textureId);
        GLES20.GlEnableVertexAttribArray(_aPos);
        GLES20.GlVertexAttribPointer(_aPos, 2, GLES20.GlFloat, false, 0, _cornerBuffer);
        GLES20.GlEnableVertexAttribArray(_aTex);
        GLES20.GlVertexAttribPointer(_aTex, 2, GLES20.GlFloat, false, 0, _texBuffer);
        GLES20.GlDrawArrays(GLES20.GlTriangleStrip, 0, 4);
    }

    // ---- background blur ----

    // The last drawing with blur: where each corner of the picture is upright (vUp) says where to look in the blurred picture and in the mask.
    private const string BlendVertex = """
        uniform mat4 uPos;
        uniform mat4 uTex;
        uniform mat4 uUp;
        uniform mat4 uMask;
        attribute vec4 aPos;
        attribute vec4 aTex;
        varying vec2 vTex;
        varying vec2 vUp;
        varying vec2 vMask;
        void main()
        {
            gl_Position = uPos * aPos;
            vTex = (uTex * aTex).xy;
            vec4 up = uUp * aPos;
            vUp = up.xy * 0.5 + 0.5;
            vMask = (uMask * up).xy * 0.5 + 0.5;
        }
        """;

    private const string BlendFragment = """
        #extension GL_OES_EGL_image_external : require
        precision mediump float;
        varying vec2 vTex;
        varying vec2 vUp;
        varying vec2 vMask;
        uniform samplerExternalOES sTex;
        uniform sampler2D sBlurred;
        uniform sampler2D sMask;
        void main()
        {
            float person = texture2D(sMask, vMask).r;
            gl_FragColor = mix(texture2D(sBlurred, vUp), texture2D(sTex, vTex), person);
        }
        """;

    // One direction of a Gaussian blur (9 pixels wide, in 5 reads), of a picture that fills what is drawn.
    private const string BoxVertex = """
        attribute vec4 aPos;
        varying vec2 vTex;
        void main() { gl_Position = aPos; vTex = aPos.xy * 0.5 + 0.5; }
        """;

    private const string BoxFragment = """
        precision mediump float;
        varying vec2 vTex;
        uniform sampler2D sTex;
        uniform vec2 uStep;
        void main()
        {
            vec4 c = texture2D(sTex, vTex) * 0.2270270270;
            c += (texture2D(sTex, vTex + uStep * 1.3846153846) + texture2D(sTex, vTex - uStep * 1.3846153846)) * 0.3162162162;
            c += (texture2D(sTex, vTex + uStep * 3.2307692308) + texture2D(sTex, vTex - uStep * 3.2307692308)) * 0.0702702703;
            gl_FragColor = c;
        }
        """;

    private void DrawBlended(float[] position)
    {
        GLES20.GlUseProgram(_blurProgram);
        GLES20.GlUniformMatrix4fv(_bPos, 1, false, position, 0);
        GLES20.GlUniformMatrix4fv(_bTex, 1, false, _texMatrix, 0);
        GLES20.GlUniformMatrix4fv(_bUp, 1, false, _upMatrix, 0);
        GLES20.GlUniformMatrix4fv(_bMask, 1, false, _maskMatrix, 0);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlBindTexture(GLES11Ext.GlTextureExternalOes, _textureId);
        GLES20.GlUniform1i(_bSharp, 0);
        GLES20.GlActiveTexture(GLES20.GlTexture1);
        GLES20.GlBindTexture(GLES20.GlTexture2d, _fboTexture[0]);
        GLES20.GlUniform1i(_bBlurred, 1);
        GLES20.GlActiveTexture(GLES20.GlTexture2);
        GLES20.GlBindTexture(GLES20.GlTexture2d, _maskTexture);
        GLES20.GlUniform1i(_bMaskTex, 2);
        GLES20.GlEnableVertexAttribArray(_bAPos);
        GLES20.GlVertexAttribPointer(_bAPos, 2, GLES20.GlFloat, false, 0, _cornerBuffer);
        GLES20.GlEnableVertexAttribArray(_bATex);
        GLES20.GlVertexAttribPointer(_bATex, 2, GLES20.GlFloat, false, 0, _texBuffer);
        GLES20.GlDrawArrays(GLES20.GlTriangleStrip, 0, 4);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
    }

    // Before the pictures of this frame are drawn: the small blurred picture, and (when a picture is about to be sent) a new mask from the model.
    private void PrepareBlur(bool updateMask)
    {
        if (_model == null)
        {
            try { _model = new PersonMask(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _modelFailed = true;
                Note?.Invoke("Background blur could not start: " + ex.Message);
                return;
            }
        }
        EGL14.EglMakeCurrent(_egl, _pbuffer, _pbuffer, _eglContext);
        if (_blurProgram == 0) BuildBlurPrograms();
        if (_blurBuiltFor != _width * 100_000 + _height) BuildBlurTargets();

        Android.Opengl.Matrix.SetIdentityM(_upMatrix, 0);
        Android.Opengl.Matrix.RotateM(_upMatrix, 0, -GlTurn, 0, 0, 1);

        // The small picture, upright, then blurred twice each way between it and its twin.
        Target(0, _smallW, _smallH);
        DrawCamera(_upMatrix);
        GLES20.GlUseProgram(_boxProgram);
        GLES20.GlEnableVertexAttribArray(_xAPos);
        GLES20.GlVertexAttribPointer(_xAPos, 2, GLES20.GlFloat, false, 0, _cornerBuffer);
        GLES20.GlUniform1i(_xTex, 0);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        for (int pass = 0; pass < 2; pass++)
        {
            Target(1, _smallW, _smallH);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fboTexture[0]);
            GLES20.GlUniform2f(_xStep, 1f / _smallW, 0);
            GLES20.GlDrawArrays(GLES20.GlTriangleStrip, 0, 4);
            Target(0, _smallW, _smallH);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fboTexture[1]);
            GLES20.GlUniform2f(_xStep, 0, 1f / _smallH);
            GLES20.GlDrawArrays(GLES20.GlTriangleStrip, 0, 4);
        }

        if (updateMask)
        {
            // The model's picture: the upright picture kept in shape inside 384x216 (a phone held upright fills the middle), read back top row first.
            Android.Opengl.Matrix.MultiplyMM(_modelMatrix, 0, _maskMatrix, 0, _upMatrix, 0);
            Target(2, PersonMask.Width, PersonMask.Height);
            GLES20.GlClearColor(0, 0, 0, 1);
            GLES20.GlClear(GLES20.GlColorBufferBit);
            DrawCamera(_modelMatrix);
            _readBack!.Position(0);
            GLES20.GlReadPixels(0, 0, PersonMask.Width, PersonMask.Height, GLES20.GlRgba, GLES20.GlUnsignedByte, _readBack);
            _readBack.Position(0);
            _readBack.Get(_readBytes);
            var input = _model.Input;
            const int plane = PersonMask.Width * PersonMask.Height;
            for (int row = 0; row < PersonMask.Height; row++)
            {
                int from = (PersonMask.Height - 1 - row) * PersonMask.Width * 4, to = row * PersonMask.Width;
                for (int x = 0; x < PersonMask.Width; x++, from += 4)
                {
                    input[to + x] = _readBytes[from] / 255f;
                    input[plane + to + x] = _readBytes[from + 1] / 255f;
                    input[2 * plane + to + x] = _readBytes[from + 2] / 255f;
                }
            }
            var mask = _model.Run();
            // Back to OpenGL's order (bottom row first), as a one-channel texture laid over the model's picture.
            for (int row = 0; row < PersonMask.Height; row++)
                mask.Slice(row * PersonMask.Width, PersonMask.Width).CopyTo(_maskRows.AsSpan((PersonMask.Height - 1 - row) * PersonMask.Width));
            _maskUpload!.Position(0);
            _maskUpload.Put(_maskRows);
            _maskUpload.Position(0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _maskTexture);
            GLES20.GlPixelStorei(GLES20.GlUnpackAlignment, 1);
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlLuminance, PersonMask.Width, PersonMask.Height, 0, GLES20.GlLuminance, GLES20.GlUnsignedByte, _maskUpload);
            _haveMask = true;
        }
        GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, 0);
    }

    private void Target(int index, int width, int height)
    {
        GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, _fbo[index]);
        GLES20.GlViewport(0, 0, width, height);
    }

    private void BuildBlurPrograms()
    {
        _blurProgram = Link(BlendVertex, BlendFragment);
        _bPos = GLES20.GlGetUniformLocation(_blurProgram, "uPos");
        _bTex = GLES20.GlGetUniformLocation(_blurProgram, "uTex");
        _bUp = GLES20.GlGetUniformLocation(_blurProgram, "uUp");
        _bMask = GLES20.GlGetUniformLocation(_blurProgram, "uMask");
        _bSharp = GLES20.GlGetUniformLocation(_blurProgram, "sTex");
        _bBlurred = GLES20.GlGetUniformLocation(_blurProgram, "sBlurred");
        _bMaskTex = GLES20.GlGetUniformLocation(_blurProgram, "sMask");
        _bAPos = GLES20.GlGetAttribLocation(_blurProgram, "aPos");
        _bATex = GLES20.GlGetAttribLocation(_blurProgram, "aTex");
        _boxProgram = Link(BoxVertex, BoxFragment);
        _xStep = GLES20.GlGetUniformLocation(_boxProgram, "uStep");
        _xTex = GLES20.GlGetUniformLocation(_boxProgram, "sTex");
        _xAPos = GLES20.GlGetAttribLocation(_boxProgram, "aPos");
        GLES20.GlGenFramebuffers(3, _fbo, 0);
        GLES20.GlGenTextures(3, _fboTexture, 0);
        var mask = new int[1];
        GLES20.GlGenTextures(1, mask, 0);
        _maskTexture = mask[0];
        Texture(_maskTexture);
        _readBytes = new byte[PersonMask.Width * PersonMask.Height * 4];
        _maskRows = new byte[PersonMask.Width * PersonMask.Height];
        _readBack = Java.Nio.ByteBuffer.AllocateDirect(_readBytes.Length).Order(Java.Nio.ByteOrder.NativeOrder()!);
        _maskUpload = Java.Nio.ByteBuffer.AllocateDirect(_maskRows.Length);
    }

    // The pictures drawn into for the picture being sent now (its size changes when the phone is turned).
    private void BuildBlurTargets()
    {
        _blurBuiltFor = _width * 100_000 + _height;
        _smallW = Math.Max(_width / 8, 8);
        _smallH = Math.Max(_height / 8, 8);
        (int W, int H)[] sizes = [(_smallW, _smallH), (_smallW, _smallH), (PersonMask.Width, PersonMask.Height)];
        for (int i = 0; i < 3; i++)
        {
            Texture(_fboTexture[i]);
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, sizes[i].W, sizes[i].H, 0, GLES20.GlRgba, GLES20.GlUnsignedByte, null);
            GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, _fbo[i]);
            GLES20.GlFramebufferTexture2D(GLES20.GlFramebuffer, GLES20.GlColorAttachment0, GLES20.GlTexture2d, _fboTexture[i], 0);
            if (GLES20.GlCheckFramebufferStatus(GLES20.GlFramebuffer) != GLES20.GlFramebufferComplete) throw new InvalidOperationException("OpenGL could not draw the blurred picture.");
        }
        GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, 0);
        // Where the upright picture lies in the model's 384x216: as big as fits, in the middle.
        double fit = Math.Min((double)PersonMask.Width / _width, (double)PersonMask.Height / _height);
        Android.Opengl.Matrix.SetIdentityM(_maskMatrix, 0);
        Android.Opengl.Matrix.ScaleM(_maskMatrix, 0, (float)(_width * fit / PersonMask.Width), (float)(_height * fit / PersonMask.Height), 1);
        _haveMask = false;
    }

    private static void Texture(int id)
    {
        GLES20.GlBindTexture(GLES20.GlTexture2d, id);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapS, GLES20.GlClampToEdge);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapT, GLES20.GlClampToEdge);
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
        _model?.Dispose();
        _model = null;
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
