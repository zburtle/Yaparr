using Avalonia;
using Avalonia.Controls;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Pinned messages of a channel: "Pinned messages" in a room's menu lists the pins of the channel on show (each a card with Go to message, and Unpin
// where allowed), and the long-press menu of a message pins it or takes its pin down. Anyone in the room can pin; the pinner, owners and admins unpin.
public sealed partial class MainView
{
    private PinnedMessage? PinOf(Chat chat, Line line) =>
        chat.Room is { } room && line.Source is { } source
            ? room.GetPinnedMessages(source.Channel ?? RoomChannels.DefaultText).FirstOrDefault(p => p.MessageKey == source.Key)
            : null;

    private bool CanUnpin(Chat chat, PinnedMessage pin) =>
        chat.Room is { } room && !chat.Banned && (room.MyRole >= RoomRole.Admin || (_session?.Node is { } node && node.IsMyDevice(pin.PinnedBy)));

    private void AddPinActions(Chat chat, Line line)
    {
        if (chat.Room is not { } room || line.Source is not { } source) return;
        var pin = PinOf(chat, line);
        if (pin == null)
            AddAction("Pin to channel", () =>
            {
                try { room.PinMessage(source); ShowChatNote(chat, "Pinned to this channel"); }
                catch (InvalidOperationException ex) { ShowChatNote(chat, ex.Message); }
            });
        else if (CanUnpin(chat, pin))
            AddAction("Unpin from channel", () => Unpin(chat, pin));
    }

    private void Unpin(Chat chat, PinnedMessage pin)
    {
        try { chat.Room?.UnpinMessage(pin.Id); ShowChatNote(chat, "Unpinned"); }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { ShowChatNote(chat, ex.Message); }
    }

    // The pins of the channel on show, newest pin first, as cards in the sheet: who wrote it and when, the words (the first few lines),
    // who pinned it, and Go to message and Unpin. A long message is cut short here; Go to message shows all of it.
    private void ShowPinnedMessages(Chat chat)
    {
        if (chat.Room is not { } room) return;
        var pins = room.GetPinnedMessages(chat.CurrentChannel).OrderByDescending(p => p.PinnedAt).ToList();
        ActionTitle.Text = pins.Count == 0 ? "Pinned messages" : pins.Count == 1 ? "1 pinned message" : $"{pins.Count} pinned messages";
        ActionList.Children.Clear();
        if (pins.Count == 0)
            ActionList.Children.Add(new TextBlock
            {
                Text = "Nothing is pinned in this channel. Long-press a message to pin it.", FontSize = 15, TextWrapping = TextWrapping.Wrap,
                Foreground = Yaparr.AndroidApp.Theme.Brush("Muted"), Margin = new Thickness(16, 4, 16, 12),
            });
        foreach (var pin in pins) ActionList.Children.Add(PinCard(chat, pin));
        ActionPanel.IsVisible = true;
    }

    private Control PinCard(Chat chat, PinnedMessage pin)
    {
        var account = pin.Author.Value;
        var face = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18), VerticalAlignment = VerticalAlignment.Top,
            Background = AvatarBrushes.For(account) ?? Yaparr.AndroidApp.Theme.TintFor(pin.AuthorName),
            Child = AvatarBrushes.For(account) != null ? null : new TextBlock
            {
                Text = pin.AuthorName.Length == 0 ? "?" : new System.Globalization.StringInfo(pin.AuthorName).SubstringByTextElements(0, 1).ToUpperInvariant(),
                FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var head = new DockPanel();
        var when = new TextBlock { Text = ListTime.Of(pin.MessageTime, DateTimeOffset.Now), FontSize = 13, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(when, Dock.Right);
        head.Children.Add(when);
        head.Children.Add(new TextBlock { Text = pin.AuthorName, FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });

        var words = pin.Text.Trim();
        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(head);
        body.Children.Add(new TextBlock { Text = words.Length == 0 ? "(no words)" : words, FontSize = 15, TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(new TextBlock
        {
            Text = "Pinned by " + pin.PinnedByName + (pin.Edited ? " · edited" : ""), FontSize = 13, Foreground = Yaparr.AndroidApp.Theme.Brush("Muted"),
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0),
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 0) };
        buttons.Children.Add(PinButton("Go to message", "Accent", async () => await GoToMessageAsync(chat, pin.MessageKey)));
        if (CanUnpin(chat, pin)) buttons.Children.Add(PinButton("Unpin", "Bad", () => Unpin(chat, pin)));
        body.Children.Add(buttons);

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        Grid.SetColumn(body, 1);
        row.Children.Add(face);
        row.Children.Add(body);
        return new Border { Classes = { "card" }, Padding = new Thickness(14, 12, 10, 6), Margin = new Thickness(12, 4), Child = row };
    }

    private Button PinButton(string label, string colour, Action act)
    {
        var button = new Button
        {
            Content = label, FontSize = 14, MinHeight = 40, Padding = new Thickness(12, 0), VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, Foreground = Yaparr.AndroidApp.Theme.Brush(colour),
        };
        button.Click += (_, _) => { ActionPanel.IsVisible = false; act(); };
        return button;
    }
}
