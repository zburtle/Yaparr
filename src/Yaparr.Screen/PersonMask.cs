using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace Yaparr.Screen;

/// <summary>
/// Finds the person in a camera picture, for background blur: Robust Video Matting's MobileNetV3 model (GPL-3.0, built into this assembly) run by ONNX Runtime
/// on the processor. It takes a 384x216 picture as three planes of red, green and blue from 0 to 1 (<see cref="Input"/>) and gives a soft alpha for each of those
/// pixels (how much of it is the person, with fine detail in hair), kept as 0 to 255 (<see cref="Mask"/>). The model remembers the pictures before (its recurrent
/// state, kept between calls), which is what keeps the edge steady, so it must see consecutive pictures of one camera. About 15 ms a picture; used from one thread at a time.
/// </summary>
public sealed class PersonMask : IDisposable
{
    public const int Width = 384, Height = 216;
    private const string ModelResource = "rvm_mobilenetv3_fp16.onnx";
    private const float DownsampleRatio = 0.5f;   // the model looks at the picture at this scale for the shape, and refines the edge at full size

    private readonly InferenceSession _session;
    private readonly RunOptions _run = new();
    private readonly float[] _input = new float[3 * Width * Height];
    private readonly Float16[] _input16 = new Float16[3 * Width * Height];
    private readonly OrtValue _inputValue, _ratioValue;
    private readonly float[] _ratio = [DownsampleRatio];
    private readonly string[] _inputNames = ["src", "r1i", "r2i", "r3i", "r4i", "downsample_ratio"];
    private readonly string[] _outputNames = ["pha", "r1o", "r2o", "r3o", "r4o"];
    private readonly byte[] _mask = new byte[Width * Height];
    private OrtValue[]? _state;                      // the four recurrent states from the last run; null before the first
    private readonly OrtValue[] _zeroState;
    private readonly Float16[] _zero = [new Float16(0)];

    [DllImport("libc", EntryPoint = "setenv")] private static extern int SetEnv(string name, string value, int overwrite);

    static PersonMask()
    {
        // ONNX Runtime reports its use to Microsoft unless told not to: through its own internet client (1DS, on Linux, macOS and Android), which it only
        // leaves out when ORT_DISABLE_TELEMETRY is set before it starts, and on Windows through the system's event tracing, which the call below turns off.
        // Yaparr reports nothing about its use. On Linux and Android .NET keeps its own copy of the environment, so the variable is set in the process's too.
        Environment.SetEnvironmentVariable("ORT_DISABLE_TELEMETRY", "1");
        if (!OperatingSystem.IsWindows())
        {
            try { SetEnv("ORT_DISABLE_TELEMETRY", "1", 1); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
        try { OrtEnv.Instance().DisableTelemetryEvents(); }
        catch (Exception ex) when (ex is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or TypeInitializationException) { }
    }

    public PersonMask()
    {
        byte[] model;
        using (var stream = typeof(PersonMask).Assembly.GetManifestResourceStream(ModelResource) ?? throw new InvalidOperationException("The person model is missing from this build."))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            model = copy.ToArray();
        }
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = 2, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL };
        _session = new InferenceSession(model, options);
        _inputValue = OrtValue.CreateTensorValueFromMemory(_input16, [1, 3, Height, Width]);
        _ratioValue = OrtValue.CreateTensorValueFromMemory(_ratio, [1]);
        _zeroState = [.. Enumerable.Range(0, 4).Select(_ => OrtValue.CreateTensorValueFromMemory(_zero, [1, 1, 1, 1]))];
    }

    /// <summary>Why the model cannot run here (ONNX Runtime's native library did not load), or null when it can. Tried once.</summary>
    public static string? WhyNotSupported => s_why.Value;
    private static readonly Lazy<string?> s_why = new(() =>
    {
        try { using var _ = new PersonMask(); return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return "Background blur is not available here: " + ex.Message; }
    });

    /// <summary>Where the picture goes: the red plane, then green, then blue, each <see cref="Width"/> x <see cref="Height"/>, from 0 to 1.</summary>
    public Span<float> Input => _input;

    /// <summary>The last mask, <see cref="Width"/> x <see cref="Height"/>: 255 where the person is, 0 for the background.</summary>
    public ReadOnlySpan<byte> Mask => _mask;

    /// <summary>Runs the model on <see cref="Input"/> and updates <see cref="Mask"/>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public ReadOnlySpan<byte> Run()
    {
        for (int i = 0; i < _input.Length; i++) _input16[i] = new Float16(BitConverter.HalfToUInt16Bits((Half)_input[i]));
        var state = _state ?? _zeroState;
        using var outputs = _session.Run(_run, _inputNames, [_inputValue, state[0], state[1], state[2], state[3], _ratioValue], _outputNames);
        var alpha = outputs[0].GetTensorDataAsSpan<Float16>();
        for (int i = 0; i < _mask.Length; i++)
        {
            float a = (float)BitConverter.UInt16BitsToHalf(alpha[i].value);
            _mask[i] = (byte)(a <= 0 ? 0 : a >= 1 ? 255 : a * 255 + 0.5f);
        }
        // The states stay for the next picture: copied out of the outputs (which go with this call).
        var next = new OrtValue[4];
        for (int k = 0; k < 4; k++)
        {
            var info = outputs[k + 1].GetTensorTypeAndShape();
            var data = outputs[k + 1].GetTensorDataAsSpan<Float16>().ToArray();
            next[k] = OrtValue.CreateTensorValueFromMemory(data, info.Shape);
            _keep.Add(data);
        }
        if (_state != null) foreach (var old in _state) old.Dispose();
        while (_keep.Count > 4) _keep.RemoveAt(0);
        _state = next;
        return _mask;
    }

    private readonly List<Float16[]> _keep = [];   // the arrays the states are made over, held so that they are not collected while in use

    public void Dispose()
    {
        if (_state != null) foreach (var s in _state) s.Dispose();
        foreach (var z in _zeroState) z.Dispose();
        _inputValue.Dispose();
        _ratioValue.Dispose();
        _run.Dispose();
        _session.Dispose();
    }
}
