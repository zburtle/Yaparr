using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Yaparr.Desktop;

/// <summary>Every keyboard shortcut of the window, as Help > Keyboard shortcuts lists them (Ctrl+/ opens it too).</summary>
public static class KeyboardShortcuts
{
    public static readonly IReadOnlyList<(string Group, string Keys, string What)> All = new (string Group, string Keys, string What)[]
    {
        ("Moving around", "Ctrl+K", "Go to a room, chat or channel by name"),
        ("Moving around", "Alt+Up / Alt+Down", "Open the room or chat above or below in the sidebar"),
        ("Moving around", "Alt+Shift+Up / Alt+Shift+Down", "Open the next room or chat with unread messages"),
        ("Moving around", "Ctrl+End", "Jump to the newest message"),
        ("Moving around", "Ctrl+Shift+D", "Hide or show the sidebar"),
        ("Writing", "Enter", "Send the message"),
        ("Writing", "Shift+Enter", "Start a new line"),
        ("Writing", "Up", "Edit your last message (in an empty box)"),
        ("Writing", "Esc", "Stop replying or editing"),
        ("Seeing", "Ctrl+= / Ctrl+-", "Bigger or smaller text"),
        ("Seeing", "Ctrl+0", "Text back to the usual size"),
        ("Seeing", "Wheel, Left / Right", "In a picture shown large: zoom, the previous or next picture"),
        ("Opening", "Ctrl+Shift+F", "Search messages"),
        ("Opening", "Ctrl+Shift+N", "Notifications"),
        ("Opening", "Ctrl+,", "Settings"),
        ("Opening", "Ctrl+/", "This list"),
    }.Select(s => (s.Group, PrimaryKey.Text(s.Keys), s.What)).ToArray();
}

// The list of shortcuts, and moving between rooms and chats with the keyboard.
public partial class MainWindow
{
    private void SetUpShortcuts()
    {
        Opened += (_, _) => PrimaryKey.Rename(this);
        AddHandler(KeyDownEvent, (object? _, KeyEventArgs e) =>
        {
            if (e.Key == Key.Oem2 && PrimaryKey.Is(e.KeyModifiers))
            {
                e.Handled = true;
                _ = ShowShortcutsAsync();
                return;
            }
            if (e.Key is Key.Up or Key.Down && e.KeyModifiers is KeyModifiers.Alt or (KeyModifiers.Alt | KeyModifiers.Shift))
            {
                e.Handled = true;
                StepConversation(e.Key == Key.Down ? 1 : -1, unreadOnly: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            }
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>The rooms and chats in the order the sidebar shows them: the rooms, then the direct chats.</summary>
    private List<ConversationVm> SidebarOrder() =>
        RoomList.Items.OfType<ConversationVm>().Concat(ChatList.Items.OfType<ConversationVm>()).ToList();

    /// <summary>
    /// Which one to open next, going <paramref name="step"/> (1 down, -1 up) from <paramref name="current"/>; with <paramref name="unreadOnly"/>, the
    /// next one that has unread messages, round the end of the list. Null when there is none.
    /// </summary>
    internal static T? NextIn<T>(IReadOnlyList<T> order, T? current, int step, bool unreadOnly, Func<T, bool> hasUnread) where T : class
    {
        if (order.Count == 0) return null;
        int at = -1;
        for (int i = 0; i < order.Count && current != null; i++) if (ReferenceEquals(order[i], current)) { at = i; break; }
        if (!unreadOnly)
        {
            int next = at < 0 ? (step > 0 ? 0 : order.Count - 1) : at + step;
            return next >= 0 && next < order.Count ? order[next] : null;
        }
        int n = order.Count, start = at >= 0 ? at : step > 0 ? -1 : n;
        for (int i = 1; i <= n; i++)
        {
            int index = ((start + step * i) % n + n) % n;
            if (order[index] != current && hasUnread(order[index])) return order[index];
        }
        return null;
    }

    private void StepConversation(int step, bool unreadOnly)
    {
        var next = NextIn(SidebarOrder(), _selected, step, unreadOnly, c => c.HasUnread);
        if (next == null)
        {
            if (unreadOnly) StatusText.Text = "Nothing else is unread.";
            return;
        }
        SelectConversation(next);
        (next.InRoomList ? RoomList : ChatList).ScrollIntoView(next);
    }

    private void Shortcuts_Click(object? sender, RoutedEventArgs e) => _ = ShowShortcutsAsync();

    private async Task ShowShortcutsAsync()
    {
        var dialog = new Window
        {
            Title = "Keyboard shortcuts",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var list = new StackPanel { Spacing = 4 };
        foreach (var group in KeyboardShortcuts.All.GroupBy(s => s.Group))
        {
            list.Children.Add(new TextBlock
            {
                Text = group.Key, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, list.Children.Count == 0 ? 0 : 10, 0, 2),
            });
            foreach (var (_, keys, what) in group)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("190,*") };
                var chip = new Border
                {
                    Background = this.FindResource("BubbleOther") as IBrush,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock { Text = keys, FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontFamily = new FontFamily("Consolas, Menlo, monospace") },
                };
                var label = new TextBlock { Text = what, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(label, 1);
                row.Children.Add(chip);
                row.Children.Add(label);
                Avalonia.Automation.AutomationProperties.SetName(row, $"{keys}: {what}");
                list.Children.Add(row);
            }
        }
        var ok = new Button { Content = "OK", MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Right, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Classes.Add("primary");
        ok.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 14, Children = { list, ok } };
        await dialog.ShowCardAsync(this);
    }
}
