using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Input;

namespace Yaparr.Desktop;

/// <summary>
/// Reports when one key, or the middle, back or forward button of the mouse, goes down and up anywhere on a Mac, for push-to-talk while another program is in front
/// (a listen-only event tap, which sees events and changes none). The system asks the person once for "Input Monitoring"; until it is allowed the tap cannot be made
/// and the constructor throws, so that the window falls back to watching its own keys.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacGlobalKeyHook : IDisposable
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const int KeyDown = 10, KeyUp = 11, OtherMouseDown = 25, OtherMouseUp = 26, TapDisabledByTimeout = -2, TapDisabledByUserInput = -1;
    private const int KeyCodeField = 9, KeyAutorepeatField = 8, MouseButtonField = 3;

    private delegate nint TapCallback(nint proxy, int type, nint ev, nint userInfo);

    [DllImport(CoreGraphics)] private static extern nint CGEventTapCreate(int tap, int place, int options, ulong eventsOfInterest, TapCallback callback, nint userInfo);
    [DllImport(CoreGraphics)] private static extern void CGEventTapEnable(nint tap, [MarshalAs(UnmanagedType.I1)] bool enable);
    [DllImport(CoreGraphics)] private static extern long CGEventGetIntegerValueField(nint ev, int field);
    [DllImport(CoreGraphics)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CGPreflightListenEventAccess();
    [DllImport(CoreGraphics)][return: MarshalAs(UnmanagedType.I1)] private static extern bool CGRequestListenEventAccess();
    [DllImport(CoreFoundation)] private static extern nint CFMachPortCreateRunLoopSource(nint allocator, nint port, nint order);
    [DllImport(CoreFoundation)] private static extern nint CFRunLoopGetCurrent();
    [DllImport(CoreFoundation)] private static extern void CFRunLoopAddSource(nint loop, nint source, nint mode);
    [DllImport(CoreFoundation)] private static extern void CFRunLoopRun();
    [DllImport(CoreFoundation)] private static extern void CFRunLoopStop(nint loop);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint thing);

    private readonly int _keyCode;      // -1 for a mouse button
    private readonly int _button;       // 0 for a key; otherwise the PushToTalkTrigger button (3, 4, 5)
    private readonly Action<bool> _changed;
    private readonly TapCallback _callback;   // kept in a field so that it is not collected while the system holds on to it
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private nint _tap, _loop;
    private string? _failure;
    private bool _held;

    public MacGlobalKeyHook(PushToTalkTrigger trigger, Action<bool> changed)
    {
        _changed = changed;
        if (trigger.IsMouse) { _keyCode = -1; _button = trigger.MouseButton; }
        else _keyCode = KeyCodeOf(trigger.Key) ?? throw new InvalidOperationException($"Yaparr does not know the key code of {trigger.Key} on a Mac.");
        _callback = Callback;
        try { if (!CGPreflightListenEventAccess()) CGRequestListenEventAccess(); }
        catch (EntryPointNotFoundException) { }   // macOS before 10.15 has no such permission
        _thread = new Thread(Run) { IsBackground = true, Name = "Push to talk key" };
        _thread.Start();
        _started.Wait(5000);
        if (_failure != null) throw new InvalidOperationException(_failure);
    }

    private void Run()
    {
        try
        {
            ulong mask = (1UL << KeyDown) | (1UL << KeyUp) | (1UL << OtherMouseDown) | (1UL << OtherMouseUp);
            _tap = CGEventTapCreate(1 /* session */, 0 /* head */, 1 /* listen only */, mask, _callback, 0);
            if (_tap == 0)
            {
                _failure = "macOS did not allow listening for the key. Allow Yaparr under System Settings, Privacy & Security, Input Monitoring, then start the call again.";
                return;
            }
            nint source = CFMachPortCreateRunLoopSource(0, _tap, 0);
            _loop = CFRunLoopGetCurrent();
            CFRunLoopAddSource(_loop, source, CommonModes());
            CGEventTapEnable(_tap, true);
            _started.Set();
            CFRunLoopRun();
            CFRelease(source);
            CFRelease(_tap);
        }
        finally { _started.Set(); }
    }

    // kCFRunLoopCommonModes is a constant the library exports, read through its address.
    private static nint CommonModes()
    {
        nint library = NativeLibrary.Load(CoreFoundation);
        return Marshal.ReadIntPtr(NativeLibrary.GetExport(library, "kCFRunLoopCommonModes"));
    }

    private nint Callback(nint proxy, int type, nint ev, nint userInfo)
    {
        if (type is TapDisabledByTimeout or TapDisabledByUserInput) { CGEventTapEnable(_tap, true); return ev; }
        bool down = type is KeyDown or OtherMouseDown;
        bool mine = _keyCode >= 0
            ? type is KeyDown or KeyUp && CGEventGetIntegerValueField(ev, KeyCodeField) == _keyCode
            : type is OtherMouseDown or OtherMouseUp && CGEventGetIntegerValueField(ev, MouseButtonField) + 1 == MouseNumber(_button);
        if (!mine) return ev;
        if (down) { if (!_held) { _held = true; _changed(true); } }
        else if (_held) { _held = false; _changed(false); }
        return ev;
    }

    // Quartz counts the buttons from 0 (left, right, middle, back, forward); the settings name the middle one 3, back 4 and forward 5, the same way from 1.
    private static long MouseNumber(int button) => button;

    public void Dispose()
    {
        if (_loop != 0) { CFRunLoopStop(_loop); _loop = 0; }
        if (_thread.IsAlive) _thread.Join(1000);
    }

    /// <summary>The macOS virtual key code of a key (the same on every keyboard layout, since it names the place of the key), or null when it is not known.</summary>
    internal static int? KeyCodeOf(Key key) => key switch
    {
        Key.A => 0, Key.S => 1, Key.D => 2, Key.F => 3, Key.H => 4, Key.G => 5, Key.Z => 6, Key.X => 7, Key.C => 8, Key.V => 9, Key.B => 11,
        Key.Q => 12, Key.W => 13, Key.E => 14, Key.R => 15, Key.Y => 16, Key.T => 17, Key.D1 => 18, Key.D2 => 19, Key.D3 => 20, Key.D4 => 21,
        Key.D6 => 22, Key.D5 => 23, Key.OemPlus => 24, Key.D9 => 25, Key.D7 => 26, Key.OemMinus => 27, Key.D8 => 28, Key.D0 => 29,
        Key.OemCloseBrackets => 30, Key.O => 31, Key.U => 32, Key.OemOpenBrackets => 33, Key.I => 34, Key.P => 35, Key.Enter => 36, Key.L => 37,
        Key.J => 38, Key.OemQuotes => 39, Key.K => 40, Key.OemSemicolon => 41, Key.OemPipe => 42, Key.OemComma => 43, Key.OemQuestion => 44,
        Key.N => 45, Key.M => 46, Key.OemPeriod => 47, Key.Tab => 48, Key.Space => 49, Key.OemTilde => 50, Key.Back => 51, Key.Escape => 53,
        Key.F5 => 96, Key.F6 => 97, Key.F7 => 98, Key.F3 => 99, Key.F8 => 100, Key.F9 => 101, Key.F11 => 103, Key.F13 => 105, Key.F16 => 106,
        Key.F14 => 107, Key.F10 => 109, Key.F12 => 111, Key.F15 => 113, Key.Home => 115, Key.PageUp => 116, Key.Delete => 117, Key.F4 => 118,
        Key.End => 119, Key.F2 => 120, Key.PageDown => 121, Key.F1 => 122, Key.Left => 123, Key.Right => 124, Key.Down => 125, Key.Up => 126,
        Key.F17 => 64, Key.F18 => 79, Key.F19 => 80, Key.F20 => 90,
        _ => null,
    };
}
