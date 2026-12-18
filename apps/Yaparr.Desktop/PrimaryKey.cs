using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Yaparr.Desktop;

/// <summary>
/// The key shortcuts are made with: Ctrl on Windows and Linux, Command on a Mac. The window's shortcuts are written with <see cref="Key"/>, and the
/// words that name them (the shortcuts list, the tooltips and the menus) are turned into the Mac's by <see cref="Text"/> and <see cref="Rename"/>.
/// </summary>
internal static class PrimaryKey
{
    public static KeyModifiers Key { get; } = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    /// <summary>Whether the primary key is down (and the others are as <paramref name="others"/> says).</summary>
    public static bool Is(KeyModifiers modifiers, KeyModifiers others = KeyModifiers.None) => modifiers == (Key | others);

    /// <summary>A shortcut written for Windows, in the words of this system: on a Mac Ctrl is Cmd and Alt is Option.</summary>
    public static string Text(string shortcut) => OperatingSystem.IsMacOS()
        ? shortcut.Replace("Ctrl+", "Cmd+", StringComparison.Ordinal).Replace("Ctrl ", "Cmd ", StringComparison.Ordinal).Replace("Alt+", "Option+", StringComparison.Ordinal)
        : shortcut;

    /// <summary>Turns the shortcuts named in the tooltips and menus under <paramref name="root"/> into this system's. Does nothing but on a Mac.</summary>
    public static void Rename(Visual root)
    {
        if (!OperatingSystem.IsMacOS()) return;
        foreach (var visual in root.GetSelfAndVisualDescendants())
        {
            if (visual is not Control control) continue;
            if (ToolTip.GetTip(control) is string tip && tip.Contains("Ctrl", StringComparison.Ordinal)) ToolTip.SetTip(control, Text(tip));
            if (control is MenuItem { InputGesture: { } gesture } item && Gesture(gesture) is { } mac) item.InputGesture = mac;
            if (control is MenuItem { Header: string header } named && header.Contains("Ctrl", StringComparison.Ordinal)) named.Header = Text(header);
        }
    }

    // A menu's gesture with Ctrl made Command, so that the same key opens it.
    private static KeyGesture? Gesture(KeyGesture gesture) =>
        (gesture.KeyModifiers & KeyModifiers.Control) == 0 ? null
            : new KeyGesture(gesture.Key, (gesture.KeyModifiers & ~KeyModifiers.Control) | KeyModifiers.Meta);
}
