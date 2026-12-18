using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yaparr.Screen;

/// <summary>
/// What macOS says about the screens and about the permission to record them (CoreGraphics). FFmpeg's <c>avfoundation</c> device does the copying; its
/// screens are numbered in the order of <see cref="ActiveDisplays"/>, which is how a monitor of the share dialog finds its number.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacScreen
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [StructLayout(LayoutKind.Sequential)]
    private struct CGRect { public double X, Y, Width, Height; }

    [DllImport(CoreGraphics)] private static extern int CGGetActiveDisplayList(uint max, uint[]? ids, out uint count);
    [DllImport(CoreGraphics)] private static extern uint CGMainDisplayID();
    [DllImport(CoreGraphics)] private static extern CGRect CGDisplayBounds(uint id);
    [DllImport(CoreGraphics)] private static extern nuint CGDisplayPixelsWide(uint id);
    [DllImport(CoreGraphics)] private static extern nuint CGDisplayPixelsHigh(uint id);
    [DllImport(CoreGraphics)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightScreenCaptureAccess();
    [DllImport(CoreGraphics)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CGRequestScreenCaptureAccess();

    /// <summary>The ids of the screens that are on, in the order FFmpeg numbers them ("Capture screen 0", "Capture screen 1", ...).</summary>
    public static uint[] ActiveDisplays()
    {
        if (CGGetActiveDisplayList(0, null, out uint count) != 0 || count == 0) return [];
        var ids = new uint[count];
        return CGGetActiveDisplayList(count, ids, out count) == 0 ? ids.Take((int)count).ToArray() : [];
    }

    /// <summary>The screens as the share dialog lists them: size in pixels, position in the desktop's own units, the main screen marked.</summary>
    public static IReadOnlyList<Display> List()
    {
        uint main = CGMainDisplayID();
        var found = new List<Display>();
        foreach (uint id in ActiveDisplays())
        {
            var bounds = CGDisplayBounds(id);
            found.Add(new Display(0, id == main ? "Main display" : $"Display {found.Count + 1}", (int)bounds.X, (int)bounds.Y,
                (int)CGDisplayPixelsWide(id), (int)CGDisplayPixelsHigh(id), id == main, id));
        }
        return found;
    }

    /// <summary>The number FFmpeg gives this screen, or 0 (the first) when it is not among them or none was chosen.</summary>
    public static int NumberOf(Display? display)
    {
        if (display == null || display.Handle == 0) return 0;
        int at = Array.IndexOf(ActiveDisplays(), (uint)display.Handle);
        return at < 0 ? 0 : at;
    }

    /// <summary>Whether this program may record the screen. When it may not, this asks (the system shows its prompt once) and says whether it was allowed already.</summary>
    public static bool HasAccess()
    {
        try
        {
            if (CGPreflightScreenCaptureAccess()) return true;
            CGRequestScreenCaptureAccess();
            return false;
        }
        catch (EntryPointNotFoundException) { return true; }   // macOS before 11 asks by itself when the first picture is taken
    }
}
