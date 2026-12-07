using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Yaparr.Desktop;

// The sidebar (your profile, rooms and chats): its width is dragged on the gap beside it, and it folds away with the button at the left of the chat's
// header or Ctrl+Shift+D, for a small window. Both are kept in the settings.
public partial class MainWindow
{
    internal const double DefaultSidebarWidth = 354, MinSidebarWidth = 240, MaxSidebarWidth = 520;

    /// <summary>The width to use for what was saved: the usual one when nothing was, and never narrower or wider than the sidebar works at.</summary>
    internal static double SidebarWidthFor(double? saved) => Math.Clamp(saved ?? DefaultSidebarWidth, MinSidebarWidth, MaxSidebarWidth);

    private void SetUpSidebar()
    {
        AddHandler(KeyDownEvent, (object? _, KeyEventArgs e) =>
        {
            if (e.Key == Key.D && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)) { ToggleSidebar(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        // Dragging stops before the chat gets too narrow to read.
        MainColumns.ColumnDefinitions[1].MinWidth = 320;
        ApplySidebar();
    }

    private void ApplySidebar()
    {
        var column = MainColumns.ColumnDefinitions[0];
        bool folded = _settings.SidebarFolded;
        SidebarCard.IsVisible = SidebarSplitter.IsVisible = !folded;
        column.MinWidth = folded ? 0 : MinSidebarWidth;
        column.MaxWidth = folded ? 0 : MaxSidebarWidth;
        column.Width = new GridLength(folded ? 0 : SidebarWidthFor(_settings.SidebarWidth));
        var tip = folded ? "Show the sidebar (Ctrl+Shift+D)" : "Hide the sidebar (Ctrl+Shift+D)";
        ToolTip.SetTip(SidebarFoldButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(SidebarFoldButton, folded ? "Show the sidebar" : "Hide the sidebar");
    }

    private void ToggleSidebar()
    {
        _settings.SidebarFolded = !_settings.SidebarFolded;
        _data.SaveSettings(_settings);
        ApplySidebar();
    }

    private void SidebarFold_Click(object? sender, RoutedEventArgs e) => ToggleSidebar();

    private void SidebarSplitter_DragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        var width = MainColumns.ColumnDefinitions[0].ActualWidth;
        // Dragged back to about the usual width: keep none, so a later change of the usual width applies.
        _settings.SidebarWidth = Math.Abs(width - DefaultSidebarWidth) < 4 ? null : Math.Round(width);
        _data.SaveSettings(_settings);
    }
}
