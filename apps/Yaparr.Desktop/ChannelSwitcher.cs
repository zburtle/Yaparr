using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>A box to type a few letters of a channel (or a room, or a category) and jump to it: every channel of every room.</summary>
public static class ChannelSwitcher
{
    public sealed record Item(ConversationVm Conv, ChatRoom Room, ChannelVm Channel, string RoomName, string ChannelName, string Notes, int Unread, long LastActive, bool InThisRoom)
    {
        public string Text => ChannelName + "   " + RoomName + (Unread > 0 ? $"   ({Unread})" : "") + (Notes.Length > 0 ? "   " + Notes : "");
        public string Haystack => (RoomName + " " + ChannelName).ToLowerInvariant();
    }

    /// <summary>What is listed for what was typed: every word must be somewhere in the room's (or category's) or channel's name; with nothing typed, channels with news first, then the ones used lately, those of the room on show before others.</summary>
    internal static List<Item> Matches(IEnumerable<Item> all, string? typed)
    {
        var words = Palette.Words(typed);
        var found = all.Where(i => words.All(w => i.Haystack.Contains(w))).ToList();
        return found.OrderByDescending(i => i.Unread > 0).ThenByDescending(i => i.InThisRoom).ThenByDescending(i => i.LastActive).ToList();
    }

    public static Task<Item?> AskAsync(Window owner, IReadOnlyList<Item> all) =>
        // A row is the channel's mark (# or a speaker, drawn as an icon) and then its name, its room and the news.
        Palette.AskAsync(owner, "Go to a channel", "Go to a channel…", typed => Matches(all, typed), item =>
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (item?.Channel is { IsText: false })
            {
                var icon = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M2,6 H5 L9,3 V13 L5,10 H2 Z M11.5,5.5 Q13.5,8 11.5,10.5"), Classes = { "ic" }, MaxWidth = 14, MaxHeight = 14 };
                row.Children.Add(icon);
            }
            else row.Children.Add(new TextBlock { Text = "#", VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = item?.Text ?? "", VerticalAlignment = VerticalAlignment.Center });
            return row;
        });
}

/// <summary>
/// A palette over the app: a box to type a few letters in and a list of what matches, high and centred, with no title bar. The arrows move through the
/// list, Enter or a double click picks, Escape or a click elsewhere puts it away. Used by the channel switcher (Ctrl+K) and by Forward.
/// </summary>
public static class Palette
{
    /// <summary>The words typed, in lower case: each must be found for a row to be listed.</summary>
    internal static string[] Words(string? typed) => (typed ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public static async Task<T?> AskAsync<T>(Window owner, string title, string placeholder, Func<string?, List<T>> match, Func<T?, Control> row) where T : class
    {
        T? result = null;
        var box = new TextBox { PlaceholderText = placeholder };
        var list = new ListBox { MaxHeight = 320 };
        var shown = new List<T>();
        list.ItemTemplate = new FuncDataTemplate<T>((item, _) => row(item));
        var dialog = new Window
        {
            Title = title,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            // A palette over the app, not a window of its own: no title bar or buttons, rounded, on a clear background.
            WindowDecorations = WindowDecorations.None,
            Background = Avalonia.Media.Brushes.Transparent,
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        // High and centred over the app, where a palette belongs.
        dialog.Opened += (_, _) =>
        {
            var scale = owner.RenderScaling;
            var x = owner.Position.X + (int)((owner.Bounds.Width * scale - dialog.Bounds.Width * scale) / 2);
            var y = owner.Position.Y + (int)(owner.Bounds.Height * scale * 0.14);
            dialog.Position = new PixelPoint(x, y);
        };
        // Clicking anywhere else puts it away.
        dialog.Deactivated += (_, _) => dialog.Close();

        void Refill()
        {
            shown = match(box.Text);
            list.ItemsSource = shown;
            if (shown.Count > 0) list.SelectedIndex = 0;
        }
        void Pick()
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= shown.Count) return;
            result = shown[list.SelectedIndex];
            dialog.Close();
        }
        box.TextChanged += (_, _) => Refill();
        list.DoubleTapped += (_, _) => Pick();
        // The keys work from the box: arrows move through the list, Enter picks, Escape closes.
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { dialog.Close(); e.Handled = true; }
            else if (e.Key == Key.Enter) { Pick(); e.Handled = true; }
            else if (e.Key is Key.Down or Key.Up && shown.Count > 0)
            {
                int next = Math.Clamp(list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, shown.Count - 1);
                list.SelectedIndex = next;
                list.ScrollIntoView(next);
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // On the app's own surface rather than the system's black and grey.
        list.Background = Avalonia.Media.Brushes.Transparent;
        dialog.Opened += (_, _) => box.Focus();
        Refill();
        var panel = new Border
        {
            Margin = new Thickness(24),
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Child = new StackPanel { Spacing = 10, Children = { box, list } },
        };
        panel.Bind(Border.BackgroundProperty, panel.GetResourceObservable("SurfaceRaised"));
        panel.Bind(Border.BorderBrushProperty, panel.GetResourceObservable("Line"));
        panel.Bind(Border.BoxShadowProperty, panel.GetResourceObservable("ElevationHigh"));
        dialog.Content = panel;
        DialogCard.EaseIn(dialog, panel);
        await dialog.ShowDialog(owner);
        return result;
    }
}
