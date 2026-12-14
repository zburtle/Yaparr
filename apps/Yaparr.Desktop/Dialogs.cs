using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace Yaparr.Desktop;

/// <summary>Small replacements for the message boxes and file pickers that WPF gives for free.</summary>
public static class Dialogs
{
    public static Task MessageAsync(Window owner, string title, string text) =>
        ChoiceAsync(owner, title, text, "OK");

    public static async Task<bool> ConfirmAsync(Window owner, string title, string text, string yes = "Yes", string no = "No") =>
        await ChoiceAsync(owner, title, text, yes, no) == yes;

    // Wide enough for the buttons to stand in one row (about 8 pixels a letter and 32 of padding each, with the gaps and the margins),
    // but no wider than a dialog should be; beyond that the row wraps.
    private static double WidthFor(string[] buttons) =>
        Math.Clamp(buttons.Sum(b => Math.Max(80, b.Length * 8 + 32)) + (buttons.Length - 1) * 8 + 32 + 16, 440, 620);

    /// <summary>
    /// Choices that each need a line of explanation: one wide button per choice, its name over what it does, the first one marked as the usual
    /// choice. Under them, smaller buttons (like "Learn more"). The label of what was picked, or null when it was closed.
    /// </summary>
    public static async Task<string?> CardChoiceAsync(Window owner, string title, string text, IReadOnlyList<(string Label, string Detail)> choices, params string[] extras)
    {
        string? result = null;
        var list = new StackPanel { Spacing = 8 };
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        foreach (var (label, detail) in choices)
        {
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 10),
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = label, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                        new TextBlock { Text = detail, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Opacity = 0.8, FontSize = 13 },
                    },
                },
            };
            Avalonia.Automation.AutomationProperties.SetName(button, $"{label}: {detail}");
            if (list.Children.Count == 0) button.Classes.Add("primary");
            button.Click += (_, _) => { result = label; dialog.Close(); };
            list.Children.Add(button);
        }
        var more = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        foreach (var label in extras)
        {
            var button = new Button { Content = label, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => { result = label; dialog.Close(); };
            more.Children.Add(button);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children = { new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, list, more },
        };
        await dialog.ShowCardAsync(owner);
        return result;
    }

    /// <summary>A list to pick one from: the index of the choice, or null when it was cancelled. A double click picks too.</summary>
    public static async Task<int?> PickAsync(Window owner, string title, string text, IReadOnlyList<string> options, string accept)
    {
        int? result = null;
        var list = new ListBox { ItemsSource = options, MaxHeight = 260, SelectedIndex = options.Count > 0 ? 0 : -1 };
        var ok = new Button { Content = accept, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Classes.Add("primary");
        var cancel = new Button { Content = "Cancel", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    list,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { ok, cancel } },
                },
            },
        };
        void Pick() { if (list.SelectedIndex >= 0) { result = list.SelectedIndex; dialog.Close(); } }
        ok.Click += (_, _) => Pick();
        cancel.Click += (_, _) => dialog.Close();
        list.DoubleTapped += (_, _) => Pick();
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { dialog.Close(); e.Handled = true; } };
        await dialog.ShowCardAsync(owner);
        return result;
    }

    /// <summary>
    /// Asks for some of <paramref name="options"/> (check boxes), at most <paramref name="max"/>. Null when cancelled; the indexes picked otherwise.
    /// Nothing is ticked at first, or what <paramref name="ticked"/> says; accepting needs at least one unless <paramref name="allowNone"/>.
    /// </summary>
    public static async Task<IReadOnlyList<int>?> PickManyAsync(Window owner, string title, string text, IReadOnlyList<string> options, string accept, int max,
        IReadOnlyList<bool>? ticked = null, bool allowNone = false)
    {
        IReadOnlyList<int>? result = null;
        var boxes = options.Select((o, i) => new CheckBox { Content = o, IsChecked = ticked != null && ticked[i] }).ToList();
        var ok = new Button { Content = accept, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = allowNone };
        ok.Classes.Add("primary");
        var cancel = new Button { Content = "Cancel", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        var count = new TextBlock { Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
        void Update()
        {
            int picked = boxes.Count(b => b.IsChecked == true);
            ok.IsEnabled = allowNone || picked > 0;
            count.Text = ticked != null ? $"{picked} of {boxes.Count} ticked" : picked == 0 ? "" : $"{picked} of at most {max}";
            foreach (var b in boxes) b.IsEnabled = b.IsChecked == true || picked < max;
        }
        foreach (var b in boxes) b.IsCheckedChanged += (_, _) => Update();
        if (ticked != null) Update();
        var holder = new StackPanel { Spacing = 2 };
        foreach (var b in boxes) holder.Children.Add(b);
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new ScrollViewer { MaxHeight = 300, Content = holder },
                    new DockPanel { Children = { count, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { ok, cancel } } } },
                },
            },
        };
        ok.Click += (_, _) => { result = boxes.Select((b, i) => (b, i)).Where(p => p.b.IsChecked == true).Select(p => p.i).ToList(); dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { dialog.Close(); e.Handled = true; } };
        await dialog.ShowCardAsync(owner);
        return result;
    }

    public static async Task<string?> ChoiceAsync(Window owner, string title, string text, params string[] buttons)
    {
        string? result = null;
        // Wraps onto a second line when the labels do not fit side by side, instead of running off the edge.
        var panel = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 8 };
        var dialog = new Window
        {
            Title = title,
            Width = WidthFor(buttons),
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 16,
                Children = { new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, panel },
            },
        };
        foreach (var label in buttons)
        {
            var button = new Button { Content = label, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => { result = label; dialog.Close(); };
            if (panel.Children.Count == 0) button.Classes.Add("primary");
            panel.Children.Add(button);
        }
        await dialog.ShowCardAsync(owner);
        return result;
    }

    public static async Task<string?> PickOpenAsync(Window owner, string title, params FilePickerFileType[] types)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = types,
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public static async Task<string?> PickSaveAsync(Window owner, string title, string suggestedName, params FilePickerFileType[] types)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            FileTypeChoices = types,
        });
        return file?.TryGetLocalPath();
    }

    public static readonly FilePickerFileType Zip = new("Zip archive") { Patterns = new[] { "*.zip" } };
    public static readonly FilePickerFileType LockedBackup = new("Locked Yaparr backup") { Patterns = new[] { "*.yapbak" } };
    public static readonly FilePickerFileType Backup = new("Yaparr backup") { Patterns = new[] { "*.yapbak", "*.zip" } };
    public static readonly FilePickerFileType WireGuard = new("WireGuard configuration") { Patterns = new[] { "*.conf" } };
    public static readonly FilePickerFileType LinkFile = new("Yaparr link file") { Patterns = new[] { "*.ylnk", "*.txt" } };
    public static readonly FilePickerFileType RelayFile = new("Yaparr relay file") { Patterns = new[] { "*.yrelay", "*.txt" } };
    public static readonly FilePickerFileType AllFiles = new("All files") { Patterns = new[] { "*" } };

    public static async Task<bool> CopyAsync(Window owner, string text)
    {
        if (owner.Clipboard is not { } clipboard) return false;
        try { await clipboard.SetTextAsync(text); return true; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
    }

    public static async Task<string?> ClipboardTextAsync(Window owner)
    {
        if (owner.Clipboard is not { } clipboard) return null;
        try { return (await clipboard.TryGetTextAsync())?.Trim(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }
}
