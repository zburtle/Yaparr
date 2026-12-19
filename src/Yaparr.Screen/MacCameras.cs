using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yaparr.Screen;

/// <summary>
/// The cameras a Mac has, asked of AVFoundation itself. FFmpeg's <c>avfoundation</c> device cannot list its devices through
/// <c>avdevice_list_input_sources</c> (it answers "not implemented"), so the names come from here; the device is then opened by name.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacCameras
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string AvFoundation = "/System/Library/Frameworks/AVFoundation.framework/AVFoundation";

    [DllImport("/usr/lib/libSystem.B.dylib")] private static extern IntPtr dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
    [DllImport(ObjC)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr target, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr target, IntPtr selector, IntPtr argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr target, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nuint SendCount(IntPtr target, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr SendAt(IntPtr target, IntPtr selector, nuint index);

    /// <summary>The names of the cameras, the default one first. Empty when there are none, or when AVFoundation cannot be asked.</summary>
    public static IReadOnlyList<string> Names()
    {
        try
        {
            if (dlopen(AvFoundation, 1) == IntPtr.Zero) return [];
            var device = objc_getClass("AVCaptureDevice");
            var strings = objc_getClass("NSString");
            if (device == IntPtr.Zero || strings == IntPtr.Zero) return [];
            var video = Send(strings, sel_registerName("stringWithUTF8String:"), "vide");   // AVMediaTypeVideo
            var all = Send(device, sel_registerName("devicesWithMediaType:"), video);
            if (all == IntPtr.Zero) return [];
            var count = SendCount(all, sel_registerName("count"));
            var at = sel_registerName("objectAtIndex:");
            var nameOf = sel_registerName("localizedName");
            var utf8 = sel_registerName("UTF8String");
            var names = new List<string>();
            for (nuint i = 0; i < count; i++)
            {
                var one = SendAt(all, at, i);
                if (one == IntPtr.Zero) continue;
                var text = Send(one, nameOf);
                if (text == IntPtr.Zero) continue;
                if (Marshal.PtrToStringUTF8(Send(text, utf8)) is { Length: > 0 } name) names.Add(name);
            }
            return names;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return []; }
    }
}
