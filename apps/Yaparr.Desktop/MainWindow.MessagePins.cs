using Avalonia.Controls;
using Avalonia.Interactivity;
using Yaparr.Chat;

namespace Yaparr.Desktop;

// Pinned messages of a channel (not the pinned rooms and chats of MainWindow.Pins.cs): the 📌 button in the header lists the pins of the channel on show, a click goes to the
// message (or, when it is no longer held, only the pin's own copy of the words is there to read), and the message menu pins and unpins.
public partial class MainWindow
{
    private PinnedMessage? PinOf(ChatRoom room, MessageVm message) =>
        room.GetPinnedMessages(message.Channel ?? RoomChannels.DefaultText).FirstOrDefault(p => p.MessageKey == message.Key);

    private bool CanUnpin(ChatRoom room, PinnedMessage pin) => room.MyRole >= RoomRole.Admin || (_node != null && _node.IsMyDevice(pin.PinnedBy));

    private void PinMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is not MessageVm { Source: { } source } || SelectedRoom is not { } room) return;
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

    private void PinnedMessages_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control button || SelectedRoom is not { } room || _selected is not { } conv) return;
        var pins = room.GetPinnedMessages(conv.CurrentChannel);
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        if (pins.Count == 0)
            flyout.Items.Add(new MenuItem { Header = "Nothing is pinned in this channel. Right-click a message to pin it.", IsEnabled = false });
        foreach (var pin in pins)
        {
            var words = pin.Text.Replace('\n', ' ');
            if (words.Length > 80) words = words[..80] + "…";
            var item = new MenuItem { Header = $"{pin.AuthorName}: {(words.Length == 0 ? "(no words)" : words)}{(pin.Edited ? " (edited)" : "")}" };
            ToolTip.SetTip(item, $"{pin.AuthorName}, {pin.MessageTime.LocalDateTime:g}\nPinned by {pin.PinnedByName}\n\n{pin.Text}{(pin.Edited ? "\n\n(edited: earlier words may still be held by others)" : "")}");
            var go = new MenuItem { Header = "Go to message" };
            go.Click += async (_, _) => await GoToMessageAsync(conv, pin.MessageKey);
            item.Items.Add(go);
            if (CanUnpin(room, pin))
            {
                var unpin = new MenuItem { Header = "Unpin" };
                unpin.Click += (_, _) => Unpin(room, pin);
                item.Items.Add(unpin);
            }
            flyout.Items.Add(item);
        }
        flyout.ShowAt(button);
    }
}
