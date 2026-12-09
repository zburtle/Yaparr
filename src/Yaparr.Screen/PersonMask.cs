using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace Yaparr.Screen;

/// <summary>
/// Finds the person in a camera picture, for background blur: MediaPipe's selfie segmentation model (the landscape one, Apache 2.0, built into this
/// assembly) run by ONNX Runtime on the processor. It takes a 256x144 picture as three planes of red, green and blue from 0 to 1 (<see cref="Input"/>) and
/// gives how sure it is that each of those pixels is the person, which is kept as 0 to 255 (<see cref="Mask"/>), smoothed over the last pictures so the
/// edge does not flicker. A few milliseconds a picture; used from one thread at a time.
/// </summary>
public sealed class PersonMask : IDisposable
{
    public const int Width = 256, Height = 144;
    private const string ModelResource = "selfie_segmentation_landscape.onnx";

    private readonly InferenceSession _session;
    private readonly RunOptions _run = new();
    private readonly float[] _input = new float[3 * Width * Height];
    private readonly OrtValue _inputValue;
    private readonly string[] _inputNames, _outputNames;
    private readonly byte[] _mask = new byte[Width * Height];
    private bool _haveMask;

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
        _inputNames = [.. _session.InputNames];
        _outputNames = [.. _session.OutputNames];
        _inputValue = OrtValue.CreateTensorValueFromMemory(_input, [1, 3, Height, Width]);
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
    public ReadOnlySpan<byte> Run()
    {
        using var outputs = _session.Run(_run, _inputNames, [_inputValue], _outputNames);
        var alphas = outputs[0].GetTensorDataAsSpan<float>();
        for (int i = 0; i < _mask.Length; i++)
        {
            // A steeper edge than the model's own (it is unsure over a few pixels around the person), then half of the last mask to keep it steady.
            float a = (alphas[i] - 0.3f) * 2.5f;
            int m = a <= 0 ? 0 : a >= 1 ? 255 : (int)(a * a * (3 - 2 * a) * 255);
            _mask[i] = _haveMask ? (byte)((_mask[i] + m + 1) >> 1) : (byte)m;
        }
        _haveMask = true;
        return _mask;
    }

    public void Dispose()
    {
        _inputValue.Dispose();
        _run.Dispose();
        _session.Dispose();
    }
}
