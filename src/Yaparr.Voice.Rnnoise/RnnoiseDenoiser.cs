using System.Reflection;
using System.Runtime.InteropServices;

namespace Yaparr.Voice.Rnnoise;

/// <summary>
/// RNNoise 0.2 (Xiph.Org's small neural network that takes noise out of speech) on one stream of 48 kHz mono audio, in pieces of
/// <see cref="FrameSize"/> samples (10 ms). Besides cleaning the piece it says how likely the piece is to be speech, which voice
/// activation uses. Not safe to use from two threads at once; each stream needs its own (RNNoise remembers what came before).
/// The native library is built by tools/rnnoise and shipped with Yaparr; <see cref="IsAvailable"/> says whether it loads here.
/// </summary>
public sealed class RnnoiseDenoiser : IDisposable
{
    /// <summary>The samples in one piece: 10 ms at 48 kHz.</summary>
    public const int FrameSize = 480;

    private const string Library = "rnnoise";

    // RNNoise works on samples the size of 16-bit ones, not -1 to 1.
    private const float Scale = 32768f, Unscale = 1f / 32768f;

    private static readonly object s_probeGate = new();
    private static bool s_probed;
    private static string? s_unavailable;

    private readonly float[] _in = new float[FrameSize], _out = new float[FrameSize];
    private IntPtr _state;

    static RnnoiseDenoiser() => NativeLibrary.SetDllImportResolver(typeof(RnnoiseDenoiser).Assembly, Resolve);

    public RnnoiseDenoiser()
    {
        _state = rnnoise_create(IntPtr.Zero);
        if (_state == IntPtr.Zero) throw new InvalidOperationException("RNNoise could not start.");
    }

    /// <summary>Whether the native library loads here; if not, why. The first answer is remembered.</summary>
    public static bool IsAvailable(out string? reason)
    {
        lock (s_probeGate)
        {
            if (!s_probed)
            {
                s_probed = true;
                try
                {
                    using var probe = new RnnoiseDenoiser();
                    if (rnnoise_get_frame_size() != FrameSize) s_unavailable = "the RNNoise library works on pieces of another size";
                }
                catch (Exception ex) { s_unavailable = Describe(ex); }
            }
            reason = s_unavailable;
            return s_unavailable == null;
        }
    }

    /// <summary>Cleans one piece of exactly <see cref="FrameSize"/> samples (-1 to 1) in place; returns how likely it was speech, from 0 to 1.</summary>
    public float Process(Span<float> piece)
    {
        if (piece.Length != FrameSize) throw new ArgumentException($"A piece must be {FrameSize} samples (10 ms).", nameof(piece));
        ObjectDisposedException.ThrowIf(_state == IntPtr.Zero, this);
        for (int i = 0; i < FrameSize; i++) _in[i] = piece[i] * Scale;
        float speech = rnnoise_process_frame(_state, _out, _in);
        for (int i = 0; i < FrameSize; i++) piece[i] = _out[i] * Unscale;
        return speech;
    }

    public void Dispose()
    {
        if (_state == IntPtr.Zero) return;
        rnnoise_destroy(_state);
        _state = IntPtr.Zero;
    }

    // Loading a native library fails in several ways, none of them worth telling apart to the person using the app.
    private static string Describe(Exception ex) => ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException
        ? "the RNNoise library could not be loaded on this system (" + (ex.InnerException ?? ex).Message + ")"
        : ex.Message;

    // First where the system looks (next to the program, and on Android in the package), then under runtimes/<rid>/native/, where a
    // build that is not for one runtime puts every one of them.
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Library) return IntPtr.Zero;
        if (NativeLibrary.TryLoad(name, assembly, path, out var handle)) return handle;
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : "";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "",
        };
        string file = OperatingSystem.IsWindows() ? "rnnoise.dll" : OperatingSystem.IsMacOS() ? "librnnoise.dylib" : "librnnoise.so";
        string candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", os + "-" + arch, "native", file);
        return File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out handle) ? handle : IntPtr.Zero;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rnnoise_create(IntPtr model);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void rnnoise_destroy(IntPtr state);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern float rnnoise_process_frame(IntPtr state, float[] output, float[] input);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int rnnoise_get_frame_size();
}
