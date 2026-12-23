using Avalonia;
using Avalonia.Media;

namespace Yaparr.Desktop;

/// <summary>The colours of the app, looked up by name in the current light or dark theme (the names are in App.axaml, and docs/styling.md says which to use).</summary>
internal static class AppTheme
{
    public static IBrush Brush(string key) =>
        Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : Brushes.Gray;
}
