using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Yaparr.Voice.DeepFilter;

/// <summary>
/// DeepFilterNet3's low-delay model (Hendrik Schröter's neural network that takes noise out of speech) on one stream of 48 kHz mono audio, in pieces of
/// <see cref="FrameSize"/> samples (10 ms); what comes out is 10 ms later than what went in. It keeps a voice much cleaner than RNNoise and takes far more of the
/// processor and memory. Not safe to use from two threads at once; each stream needs its own. Making one reads the model, which takes a noticeable part of a
/// second: not on a thread that must not wait. The native library is built by tools/deepfilter; <see cref="IsAvailable"/> says whether it loads here.
/// </summary>
public sealed unsafe class DeepFilterDenoiser : IDisposable
{
    /// <summary>The samples in one piece: 10 ms at 48 kHz.</summary>
    public const int FrameSize = 480;

    /// <summary>The file with the model, next to the program or, on Android, among the app's assets.</summary>
    public const string ModelFile = "DeepFilterNet3_ll_onnx.tar.gz";

    /// <summary>Opens the model. Looks next to the program unless an app says otherwise before the first use (Android's assets are not files).</summary>
    public static Func<Stream> OpenModel { get; set; } = () => File.OpenRead(Path.Combine(AppContext.BaseDirectory, ModelFile));

    private const string Library = "yaparr_deepfilter";

    private static readonly object s_probeGate = new();
    private static bool s_probed;
    private static string? s_unavailable;

    private IntPtr _state;

    static DeepFilterDenoiser() => NativeLibrary.SetDllImportResolver(typeof(DeepFilterDenoiser).Assembly, Resolve);

    public DeepFilterDenoiser()
    {
        Span<byte> error = stackalloc byte[256];
        error.Clear();
        // The model's 36 MB are held outside the garbage collector, which would keep them for a while after they were used.
        int room = 40 << 20, length = 0;
        byte* bytes = (byte*)NativeMemory.Alloc((nuint)room);
        try
        {
            using (var model = OpenModel())
            {
                while (model.Read(new Span<byte>(bytes + length, room - length)) is > 0 and var read)
                {
                    length += read;
                    if (length == room) bytes = (byte*)NativeMemory.Realloc(bytes, (nuint)(room = checked(room * 2)));
                }
            }
            fixed (byte* why = error) _state = yaparr_df_create(bytes, (nuint)length, why, (nuint)error.Length);
        }
        finally { NativeMemory.Free(bytes); }
        if (_state != IntPtr.Zero) return;
        int end = error.IndexOf((byte)0);
        throw new InvalidOperationException("DeepFilterNet could not start: " + Encoding.UTF8.GetString(error[..(end < 0 ? error.Length : end)]));
    }

    /// <summary>Whether the native library loads here; if not, why. The first answer is remembered. The model is not read for this, so it is quick.</summary>
    public static bool IsAvailable(out string? reason)
    {
        lock (s_probeGate)
        {
            if (!s_probed)
            {
                s_probed = true;
                try
                {
                    if (yaparr_df_frame_size() != FrameSize) s_unavailable = "the DeepFilterNet library works on pieces of another size";
                }
                catch (Exception ex) { s_unavailable = Describe(ex); }
            }
            reason = s_unavailable;
            return s_unavailable == null;
        }
    }

    /// <summary>Cleans one piece of exactly <see cref="FrameSize"/> samples (-1 to 1) in place. False when it failed: the piece is then as it was, and this should be let go.</summary>
    public bool Process(Span<float> piece)
    {
        if (piece.Length != FrameSize) throw new ArgumentException($"A piece must be {FrameSize} samples (10 ms).", nameof(piece));
        ObjectDisposedException.ThrowIf(_state == IntPtr.Zero, this);
        fixed (float* p = piece) return yaparr_df_process(_state, p) == 0;
    }

    public void Dispose()
    {
        if (_state == IntPtr.Zero) return;
        yaparr_df_free(_state);
        _state = IntPtr.Zero;
    }

    // Loading a native library fails in several ways, none of them worth telling apart to the person using the app.
    private static string Describe(Exception ex) => ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException
        ? "the DeepFilterNet library could not be loaded on this system (" + (ex.InnerException ?? ex).Message + ")"
        : ex.Message;

    // The same places as RnnoiseDenoiser: where the system looks, then runtimes/<rid>/native/.
    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Library) return IntPtr.Zero;
        if (NativeLibrary.TryLoad(name, assembly, path, out var handle)) return handle;
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : "";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => "",
        };
        string file = OperatingSystem.IsWindows() ? "yaparr_deepfilter.dll" : OperatingSystem.IsMacOS() ? "libyaparr_deepfilter.dylib" : "libyaparr_deepfilter.so";
        string candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", os + "-" + arch, "native", file);
        return File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out handle) ? handle : IntPtr.Zero;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr yaparr_df_create(byte* model, nuint modelLength, byte* error, nuint errorLength);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int yaparr_df_frame_size();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int yaparr_df_process(IntPtr state, float* frame);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void yaparr_df_free(IntPtr state);
}
