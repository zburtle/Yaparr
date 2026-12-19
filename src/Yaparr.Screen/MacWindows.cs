using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yaparr.Screen;

/// <summary>
/// The windows of a Mac and pictures of one (CoreGraphics). FFmpeg's <c>avfoundation</c> device copies only whole screens, so a window is copied by asking
/// for a picture of it, over and over. The window's number is its handle in <see cref="ShareWindow"/>. Seeing other programs' window titles, and copying
/// their windows, needs the Screen Recording permission (<see cref="MacScreen.HasAccess"/>).
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe class MacWindows
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect { public double X, Y, Width, Height; }

    [DllImport(CoreGraphics)] private static extern IntPtr CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);
    [DllImport(CoreGraphics)] private static extern IntPtr CGWindowListCreateImage(CGRect bounds, uint listOption, uint windowId, uint imageOption);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetWidth(IntPtr image);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetHeight(IntPtr image);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetBytesPerRow(IntPtr image);
    [DllImport(CoreGraphics)] private static extern nuint CGImageGetBitsPerPixel(IntPtr image);
    [DllImport(CoreGraphics)] private static extern IntPtr CGImageGetDataProvider(IntPtr image);
    [DllImport(CoreGraphics)] private static extern IntPtr CGDataProviderCopyData(IntPtr provider);
    [DllImport(CoreGraphics)] private static extern void CGImageRelease(IntPtr image);
    [DllImport(CoreGraphics)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CGRectMakeWithDictionaryRepresentation(IntPtr dictionary, out CGRect rect);

    [DllImport(CoreFoundation)] private static extern nint CFArrayGetCount(IntPtr array);
    [DllImport(CoreFoundation)] private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
    [DllImport(CoreFoundation)] private static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(CoreFoundation)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CFStringGetCString(IntPtr text, byte[] buffer, nint size, uint encoding);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(IntPtr text);
    [DllImport(CoreFoundation)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CFNumberGetValue(IntPtr number, int type, out long value);
    [DllImport(CoreFoundation)] private static extern byte* CFDataGetBytePtr(IntPtr data);
    [DllImport(CoreFoundation)] private static extern nint CFDataGetLength(IntPtr data);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr thing);

    private const uint Utf8 = 0x08000100;
    private const int SInt64 = 4;
    private const uint OnScreenOnly = 1, ExcludeDesktopElements = 16;
    private const uint IncludingWindow = 8;                 // kCGWindowListOptionIncludingWindow
    private const uint IgnoreFraming = 1, BestResolution = 8;   // kCGWindowImageBoundsIgnoreFraming, kCGWindowImageBestResolution

    /// <summary>The windows that are open and on a screen: ordinary ones (not the menu bar or the Dock), of a useful size. The biggest first.</summary>
    public static IReadOnlyList<ShareWindow> List(int? exceptProcessId)
    {
        var found = new List<ShareWindow>();
        var all = CGWindowListCopyWindowInfo(OnScreenOnly | ExcludeDesktopElements, 0);
        if (all == IntPtr.Zero) return found;
        var number = Key("kCGWindowNumber"); var owner = Key("kCGWindowOwnerName"); var name = Key("kCGWindowName");
        var pid = Key("kCGWindowOwnerPID"); var layer = Key("kCGWindowLayer"); var bounds = Key("kCGWindowBounds");
        try
        {
            for (nint i = 0, n = CFArrayGetCount(all); i < n; i++)
            {
                var d = CFArrayGetValueAtIndex(all, i);
                if (Int(d, layer) != 0) continue;                     // layer 0 is where programs' windows are; the menu bar, the Dock and pop-ups are above it
                if (Int(d, pid) is not { } owningPid || owningPid == exceptProcessId) continue;
                if (Int(d, number) is not { } id) continue;
                var title = Text(d, name)?.Trim() ?? "";
                if (title.Length == 0) continue;
                if (CFDictionaryGetValue(d, bounds) is var b && b == IntPtr.Zero || !CGRectMakeWithDictionaryRepresentation(b, out var r)) continue;
                int width = (int)r.Width, height = (int)r.Height;
                if (width < 120 || height < 80) continue;
                found.Add(new ShareWindow(id, title, Text(d, owner) ?? "", width, height));
            }
        }
        finally { CFRelease(all); foreach (var k in new[] { number, owner, name, pid, layer, bounds }) CFRelease(k); }
        return found.OrderByDescending(w => (long)w.Width * w.Height).ToList();
    }

    public static ShareWindow? Find(long id) => List(null).FirstOrDefault(w => w.Handle == id);

    /// <summary>The process that owns a window; 0 when it is not open.</summary>
    public static int ProcessId(long id)
    {
        var all = CGWindowListCopyWindowInfo(OnScreenOnly, 0);
        if (all == IntPtr.Zero) return 0;
        var number = Key("kCGWindowNumber"); var pid = Key("kCGWindowOwnerPID");
        try
        {
            for (nint i = 0, n = CFArrayGetCount(all); i < n; i++)
            {
                var d = CFArrayGetValueAtIndex(all, i);
                if (Int(d, number) == id) return (int)(Int(d, pid) ?? 0);
            }
            return 0;
        }
        finally { CFRelease(all); CFRelease(number); CFRelease(pid); }
    }

    /// <summary>
    /// One picture of the window (its own pixels, whatever covers it): bytes of 32 bits a pixel, blue first, with the width and height; null when the
    /// window is gone or may not be copied.
    /// </summary>
    public static (byte[] Pixels, int Width, int Height, int RowBytes)? Picture(long id)
    {
        var nothing = new CGRect { X = double.PositiveInfinity, Y = double.PositiveInfinity };   // CGRectNull: the window's own bounds
        var image = CGWindowListCreateImage(nothing, IncludingWindow, (uint)id, IgnoreFraming | BestResolution);
        if (image == IntPtr.Zero) return null;
        try
        {
            int width = (int)CGImageGetWidth(image), height = (int)CGImageGetHeight(image), row = (int)CGImageGetBytesPerRow(image);
            if (width <= 0 || height <= 0 || CGImageGetBitsPerPixel(image) != 32) return null;
            var data = CGDataProviderCopyData(CGImageGetDataProvider(image));
            if (data == IntPtr.Zero) return null;
            try
            {
                if (CFDataGetLength(data) < (long)row * height) return null;
                var pixels = new byte[row * height];
                Marshal.Copy((IntPtr)CFDataGetBytePtr(data), pixels, 0, pixels.Length);
                return (pixels, width, height, row);
            }
            finally { CFRelease(data); }
        }
        finally { CGImageRelease(image); }
    }

    private static IntPtr Key(string name) => CFStringCreateWithCString(IntPtr.Zero, name, Utf8);

    private static long? Int(IntPtr dictionary, IntPtr key) =>
        CFDictionaryGetValue(dictionary, key) is var v && v != IntPtr.Zero && CFNumberGetValue(v, SInt64, out long value) ? value : null;

    private static string? Text(IntPtr dictionary, IntPtr key)
    {
        var v = CFDictionaryGetValue(dictionary, key);
        if (v == IntPtr.Zero) return null;
        var buffer = new byte[CFStringGetLength(v) * 4 + 1];
        return CFStringGetCString(v, buffer, buffer.Length, Utf8) ? System.Text.Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)) : null;
    }
}
