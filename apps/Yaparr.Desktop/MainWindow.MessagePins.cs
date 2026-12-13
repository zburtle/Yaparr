using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.Desktop;

// Pinned messages of a channel (not the pinned rooms and chats of MainWindow.Pins.cs): the 📌 button in the header lists the pins of the channel on show, a click goes to the
// message (or, when it is no longer held, only the pin's own copy of the words is there to read), and the message menu pins and unpins.
public partial class MainWindow
{
    private PinnedMessage? PinOf(ChatRoom room, MessageVm message) =>
        room.GetPinnedMessages(message.Channel ?? RoomChannels.DefaultText).FirstOrDefault(p => p.MessageKey == message.Key);

    private bool CanUnpin(ChatRoom room, PinnedMessage pin) => !BannedFromShownRoom && (room.MyRole >= RoomRole.Admin || (_node != null && _node.IsMyDevice(pin.PinnedBy)));

    private void PinMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is not MessageVm message || SelectedRoom is not { } room) return;
        // A message you have just sent is on show before the room hands it back, so it carries no record of itself yet: the room's history has it.
        var source = message.Source ?? room.GetHistory().FirstOrDefault(m => m.Key == message.Key);
        if (source == null) return;
        try { room.PinMessage(source); StatusText.Text = "Pinned to this channel."; }
        catch (InvalidOperationException ex) { StatusText.Text = ex.Message; }
    }

    private void UnpinMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is not MessageVm message || SelectedRoom is not { } room || PinOf(room, message) is not { } pin) return;
        Unpin(room, pin);
    }

    private void Unpin(ChatRoom room, PinnedMessage pin)
    {
        try { room.UnpinMessage(pin.Id); StatusText.Text = "Unpinned."; }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { StatusText.Text = ex.Message; }
    }

    // The pins of the channel on show, newest pin first, as cards in a panel under the button: who wrote it and when, the words (the first few lines),
    // who pinned it, and Jump and Unpin. A long message is cut short here; Jump shows all of it.
    private void PinnedMessages_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || SelectedRoom is not { } room || _selected is not { } conv) return;
        var pins = room.GetPinnedMessages(conv.CurrentChannel).OrderByDescending(p => p.PinnedAt).ToList();
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedRight };

        var list = new StackPanel { Spacing = 8 };
        foreach (var pin in pins)
            list.Children.Add(PinCard(pin,
                async () => { flyout.Hide(); await GoToMessageAsync(conv, pin.MessageKey); },
                CanUnpin(room, pin) ? () => { flyout.Hide(); Unpin(room, pin); } : null));
        if (pins.Count == 0)
            list.Children.Add(new TextBlock { Text = "Nothing is pinned in this channel. Right-click a message to pin it.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4) });

        var panel = new DockPanel { Width = 380 };
        var title = new TextBlock { Text = PinsTitle(pins.Count), FontWeight = FontWeight.SemiBold, FontSize = 15, Margin = new Thickness(2, 0, 0, 10) };
        DockPanel.SetDock(title, Dock.Top);
        panel.Children.Add(title);
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 460, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        flyout.Content = panel;
        flyout.ShowAt(button);
    }

    /// <summary>The heading of the pins panel: "Pinned messages", with how many when there are any.</summary>
    internal static string PinsTitle(int count) => count == 0 ? "Pinned messages" : count == 1 ? "1 pinned message" : $"{count} pinned messages";

    /// <summary>The words of a pin for its card: as written (line breaks kept), or a note when it had none.</summary>
    internal static string PinWords(PinnedMessage pin) => pin.Text.Trim().Length == 0 ? "(no words)" : pin.Text.Trim();

    /// <summary>One pin's card: the writer's face, name and time, the words, who pinned it, and Jump (and Unpin when <paramref name="unpin"/> is given).</summary>
    internal static Control PinCard(PinnedMessage pin, Func<Task> jump, Action? unpin)
    {
        var picture = AvatarPictures.For(pin.Author.Value);
        var face = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = picture ?? Avatars.BrushFor(pin.AuthorName), VerticalAlignment = VerticalAlignment.Top,
            Child = picture != null ? null : new TextBlock { Text = Avatars.Initial(pin.AuthorName), FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = pin.AuthorName, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new TextBlock { Text = ListTime.Of(pin.MessageTime, DateTimeOffset.Now), Classes = { "muted", "small" }, VerticalAlignment = VerticalAlignment.Center });

        var words = new TextBlock { Text = PinWords(pin), TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        ToolTip.SetTip(words, pin.Text.Length > 0 ? pin.Text : null);

        var foot = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var jumpButton = new Button { Content = "Jump", Classes = { "ghost" }, Padding = new Thickness(10, 3), FontSize = 12 };
        ToolTip.SetTip(jumpButton, "Go to the message");
        jumpButton.Click += async (_, _) => await jump();
        buttons.Children.Add(jumpButton);
        if (unpin != null)
        {
            var unpinButton = new Button { Content = "Unpin", Classes = { "ghost" }, Padding = new Thickness(10, 3), FontSize = 12 };
            unpinButton.Click += (_, _) => unpin();
            buttons.Children.Add(unpinButton);
        }
        DockPanel.SetDock(buttons, Dock.Right);
        foot.Children.Add(buttons);
        foot.Children.Add(new TextBlock
        {
            Text = "Pinned by " + pin.PinnedByName + (pin.Edited ? " · edited" : ""), Classes = { "muted", "small" }, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (pin.Edited) ToolTip.SetTip(foot, "Edited: earlier words may still be held by others");

        var body = new StackPanel();
        body.Children.Add(head);
        body.Children.Add(words);
        body.Children.Add(foot);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        Grid.SetColumn(body, 1);
        row.Children.Add(face);
        row.Children.Add(body);
        return new Border { Classes = { "card" }, Padding = new Thickness(12, 10), Child = row };
    }
}
