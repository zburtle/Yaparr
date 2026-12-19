using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yaparr.Screen;

/// <summary>
/// Records the sound one program plays, or everything except one program, on a Mac (macOS 14.2 or newer): a Core Audio "process tap" is put in a private
/// aggregate device and read from there. The first time, macOS asks the person to allow recording the system's sound (NSAudioCaptureUsageDescription).
/// The sound arrives as stereo, 48 kHz, floating point, like <see cref="ProcessLoopback"/>'s.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed unsafe class MacProcessTap : IDisposable
{
    public const int SampleRate = 48000;

    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyAddress { public uint Selector, Scope, Element; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamDescription
    {
        public double SampleRate; public uint FormatId, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }

    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
    [DllImport(ObjC)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr target, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr target, IntPtr selector, IntPtr argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr target, IntPtr selector, uint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendFlag(IntPtr target, IntPtr selector, byte argument);

    [DllImport(CoreAudio)] private static extern int AudioHardwareCreateProcessTap(IntPtr description, out uint tap);
    [DllImport(CoreAudio)] private static extern int AudioHardwareDestroyProcessTap(uint tap);
    [DllImport(CoreAudio)] private static extern int AudioHardwareCreateAggregateDevice(IntPtr description, out uint device);
    [DllImport(CoreAudio)] private static extern int AudioHardwareDestroyAggregateDevice(uint device);
    [DllImport(CoreAudio)] private static extern int AudioObjectGetPropertyData(uint id, ref PropertyAddress address, uint qualifierSize, void* qualifier, ref uint size, void* data);
    [DllImport(CoreAudio)] private static extern int AudioDeviceCreateIOProcID(uint device, delegate* unmanaged<uint, void*, void*, void*, void*, void*, void*, int> proc, void* client, out IntPtr procId);
    [DllImport(CoreAudio)] private static extern int AudioDeviceDestroyIOProcID(uint device, IntPtr procId);
    [DllImport(CoreAudio)] private static extern int AudioDeviceStart(uint device, IntPtr procId);
    [DllImport(CoreAudio)] private static extern int AudioDeviceStop(uint device, IntPtr procId);

    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryCreateMutable(IntPtr allocator, nint capacity, IntPtr keyCallbacks, IntPtr valueCallbacks);
    [DllImport(CoreFoundation)] private static extern void CFDictionarySetValue(IntPtr dictionary, IntPtr key, IntPtr value);
    [DllImport(CoreFoundation)] private static extern IntPtr CFArrayCreate(IntPtr allocator, IntPtr* values, nint count, IntPtr callbacks);
    [DllImport(CoreFoundation)] private static extern IntPtr CFNumberCreate(IntPtr allocator, int type, int* value);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr thing);
    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr dlsym(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    private const uint Utf8 = 0x08000100;
    private const uint FlagNonInterleaved = 0x20;

    private readonly Action<float[], int> _onSamples;
    private readonly Action<Exception>? _onFailed;
    private uint _tap, _device;
    private IntPtr _procId;
    private GCHandle _self;
    private StreamDescription _format;
    private float[] _out = new float[8192];
    private double _phase;
    private volatile bool _stopped;

    private MacProcessTap(Action<float[], int> onSamples, Action<Exception>? onFailed) { _onSamples = onSamples; _onFailed = onFailed; }

    /// <summary>Whether this Mac can tap a program's sound (macOS 14.2 or newer).</summary>
    public static bool IsSupported => OperatingSystem.IsMacOSVersionAtLeast(14, 2);

    /// <summary>
    /// Starts recording. <paramref name="processId"/> is the program to record, or with <paramref name="exclude"/> the one to leave out (everything else is recorded).
    /// <paramref name="onSamples"/> gets interleaved stereo samples and how many values are valid; it runs on a thread of Core Audio's.
    /// </summary>
    public static MacProcessTap Start(int processId, bool exclude, Action<float[], int> onSamples, Action<Exception>? onFailed = null)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("Sharing sound needs macOS 14.2 or newer.");
        var tap = new MacProcessTap(onSamples, onFailed);
        try { tap.Open(processId, exclude); }
        catch { tap.Dispose(); throw; }
        return tap;
    }

    private void Open(int processId, bool exclude)
    {
        dlopen(CoreAudio, 1);
        var descriptionClass = objc_getClass("CATapDescription");
        if (descriptionClass == IntPtr.Zero) throw new PlatformNotSupportedException("This Mac cannot record the sound of programs (no process taps).");
        var numbers = objc_getClass("NSNumber");
        var arrays = objc_getClass("NSArray");
        // A program's sound is found by its audio object, which a program has once it has played something.
        uint? processObject = ProcessObject(processId);
        IntPtr list = processObject is { } po
            ? Send(arrays, sel_registerName("arrayWithObject:"), Send(numbers, sel_registerName("numberWithUnsignedInt:"), po))
            : Send(arrays, sel_registerName("array"));
        if (!exclude && processObject == null) throw new InvalidOperationException("That program is not playing any sound yet.");
        var description = Send(Send(descriptionClass, sel_registerName("alloc")), sel_registerName(exclude ? "initStereoGlobalTapButExcludeProcesses:" : "initStereoMixdownOfProcesses:"), list);
        SendFlag(description, sel_registerName("setPrivate:"), 1);
        var uuid = Marshal.PtrToStringUTF8(Send(Send(Send(description, sel_registerName("UUID")), sel_registerName("UUIDString")), sel_registerName("UTF8String")));

        Check(AudioHardwareCreateProcessTap(description, out _tap), "recording the sound (allow it under System Settings, Privacy & Security, Screen & System Audio Recording)");

        string output = DefaultOutputUid() ?? throw new InvalidOperationException("This Mac has no sound output to record from.");
        var dict = CFDictionaryCreateMutable(IntPtr.Zero, 0, Constant("kCFTypeDictionaryKeyCallBacks"), Constant("kCFTypeDictionaryValueCallBacks"));
        var one = 1;
        Set(dict, "name", Str("Yaparr sound"));
        Set(dict, "uid", Str("com.yaparr.tap." + Guid.NewGuid().ToString("N")));
        Set(dict, "private", CFNumberCreate(IntPtr.Zero, 9, &one));   // kCFNumberIntType
        Set(dict, "master", Str(output));
        var outputItem = CFDictionaryCreateMutable(IntPtr.Zero, 0, Constant("kCFTypeDictionaryKeyCallBacks"), Constant("kCFTypeDictionaryValueCallBacks"));
        Set(outputItem, "uid", Str(output));
        var tapItem = CFDictionaryCreateMutable(IntPtr.Zero, 0, Constant("kCFTypeDictionaryKeyCallBacks"), Constant("kCFTypeDictionaryValueCallBacks"));
        Set(tapItem, "uid", Str(uuid ?? ""));
        Set(tapItem, "drift", CFNumberCreate(IntPtr.Zero, 9, &one));
        var outputs = stackalloc IntPtr[1] { outputItem };
        var taps = stackalloc IntPtr[1] { tapItem };
        Set(dict, "subdevices", CFArrayCreate(IntPtr.Zero, outputs, 1, Constant("kCFTypeArrayCallBacks")));
        Set(dict, "taps", CFArrayCreate(IntPtr.Zero, taps, 1, Constant("kCFTypeArrayCallBacks")));
        Check(AudioHardwareCreateAggregateDevice(dict, out _device), "making the device the sound is read from");

        var formatAddress = new PropertyAddress { Selector = Four("tfmt"), Scope = Four("glob"), Element = 0 };
        uint size = (uint)sizeof(StreamDescription);
        StreamDescription format;
        Check(AudioObjectGetPropertyData(_tap, ref formatAddress, 0, null, ref size, &format), "asking for the format of the sound");
        _format = format;
        if (_format.SampleRate <= 0 || _format.ChannelsPerFrame == 0) throw new InvalidOperationException("The sound has no usable format.");

        _self = GCHandle.Alloc(this);
        Check(AudioDeviceCreateIOProcID(_device, &OnAudio, (void*)GCHandle.ToIntPtr(_self), out _procId), "setting up the reading of the sound");
        Check(AudioDeviceStart(_device, _procId), "reading the sound (the device would not start)");
    }

    [UnmanagedCallersOnly]
    private static int OnAudio(uint device, void* now, void* input, void* inputTime, void* output, void* outputTime, void* client)
    {
        try
        {
            if (GCHandle.FromIntPtr((IntPtr)client).Target is MacProcessTap tap && !tap._stopped) tap.Take((byte*)input);
        }
        catch (Exception) { }
        return 0;
    }

    // An AudioBufferList: the number of buffers, then (after padding) each buffer's channels, bytes and data.
    private void Take(byte* list)
    {
        if (list == null) return;
        uint count = *(uint*)list;
        var buffers = list + 8;
        bool separate = (_format.FormatFlags & FlagNonInterleaved) != 0;
        int channels = (int)_format.ChannelsPerFrame;
        if (count == 0) return;
        int frames;
        if (separate) frames = (int)(*(uint*)(buffers + 4) / sizeof(float));
        else frames = (int)(*(uint*)(buffers + 4) / sizeof(float) / Math.Max(1, channels));
        if (frames <= 0) return;

        double step = _format.SampleRate / SampleRate;
        int outFrames = (int)Math.Ceiling(frames / step) + 2;
        if (_out.Length < outFrames * 2) _out = new float[outFrames * 2];
        int written = 0;
        double position = _phase;
        while (position < frames)
        {
            int i = (int)position;
            float left = Sample(buffers, separate, channels, i, 0), right = Sample(buffers, separate, channels, i, 1);
            _out[written++] = left;
            _out[written++] = right;
            position += step;
        }
        _phase = position - frames;
        if (written > 0) _onSamples(_out, written);
    }

    private static float Sample(byte* buffers, bool separate, int channels, int frame, int channel)
    {
        int ch = channels > 1 ? channel : 0;
        if (separate) { var b = buffers + ch * 16; return ((float*)*(IntPtr*)(b + 8))[frame]; }
        return ((float*)*(IntPtr*)(buffers + 8))[frame * channels + ch];
    }

    private static uint? ProcessObject(int pid)
    {
        var address = new PropertyAddress { Selector = Four("id2p"), Scope = Four("glob"), Element = 0 };
        uint id = 0, size = sizeof(uint);
        int p = pid;
        return AudioObjectGetPropertyData(1, ref address, sizeof(int), &p, ref size, &id) == 0 && id != 0 ? id : null;
    }

    private static string? DefaultOutputUid()
    {
        var device = new PropertyAddress { Selector = Four("dOut"), Scope = Four("glob"), Element = 0 };
        uint id = 0, size = sizeof(uint);
        if (AudioObjectGetPropertyData(1, ref device, 0, null, ref size, &id) != 0 || id == 0) return null;
        var uid = new PropertyAddress { Selector = Four("uid "), Scope = Four("glob"), Element = 0 };
        IntPtr text = IntPtr.Zero;
        size = (uint)IntPtr.Size;
        if (AudioObjectGetPropertyData(id, ref uid, 0, null, ref size, &text) != 0 || text == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(Send(text, sel_registerName("UTF8String"))); }
        finally { CFRelease(text); }
    }

    private static uint Four(string code) => (uint)(code[0] << 24 | code[1] << 16 | code[2] << 8 | code[3]);
    private static IntPtr Str(string text) => CFStringCreateWithCString(IntPtr.Zero, text, Utf8);
    private static void Set(IntPtr dictionary, string key, IntPtr value) => CFDictionarySetValue(dictionary, Str(key), value);
    private static IntPtr Constant(string name) => dlsym(dlopen(CoreFoundation, 1), name);

    private static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"Yaparr could not start {what} (macOS error {status}).");
    }

    public void Dispose()
    {
        _stopped = true;
        if (_device != 0)
        {
            if (_procId != IntPtr.Zero) { AudioDeviceStop(_device, _procId); AudioDeviceDestroyIOProcID(_device, _procId); _procId = IntPtr.Zero; }
            AudioHardwareDestroyAggregateDevice(_device);
            _device = 0;
        }
        if (_tap != 0) { AudioHardwareDestroyProcessTap(_tap); _tap = 0; }
        if (_self.IsAllocated) _self.Free();
    }
}
