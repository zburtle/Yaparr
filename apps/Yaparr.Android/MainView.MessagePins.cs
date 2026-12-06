using Avalonia.Interactivity;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Pinned messages of a channel: "Pinned messages" in a room's menu lists the pins of the channel on show (a tap goes to the message, whose menu or the pin's own
// entry unpins), and the long-press menu of a message pins it or takes its pin down. Anyone in the room can pin; the pinner, owners and admins unpin.
public sealed partial class MainView
{
    private PinnedMessage? PinOf(Chat chat, Line line) =>
        chat.Room is { } room && line.Source is { } source
            ? room.GetPinnedMessages(source.Channel ?? RoomChannels.DefaultText).FirstOrDefault(p => p.MessageKey == source.Key)
            : null;

    private bool CanUnpin(Chat chat, PinnedMessage pin) =>
        chat.Room is { } room && (room.MyRole >= RoomRole.Admin || (_session?.Node is { } node && node.IsMyDevice(pin.PinnedBy)));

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

    private void ShowPinnedMessages(Chat chat)
    {
        if (chat.Room is not { } room) return;
        var pins = room.GetPinnedMessages(chat.CurrentChannel);
        ActionTitle.Text = "Pinned messages";
        ActionList.Children.Clear();
        if (pins.Count == 0) AddAction("Nothing is pinned in this channel. Long-press a message to pin it.", () => { });
        foreach (var pin in pins)
        {
            var words = pin.Text.Replace('\n', ' ');
            if (words.Length > 100) words = words[..100] + "…";
            AddAction($"{pin.AuthorName}: {(words.Length == 0 ? "(no words)" : words)}{(pin.Edited ? " (edited)" : "")}", () => PinnedMessageChosen(chat, pin));
        }
        ActionPanel.IsVisible = true;
    }

    // A tap on a pin: go to its message, or (the other choice) unpin it when that is allowed.
    private void PinnedMessageChosen(Chat chat, PinnedMessage pin)
    {
        ActionTitle.Text = $"{pin.AuthorName}, pinned by {pin.PinnedByName}{(pin.Edited ? " (edited)" : "")}";
        ActionList.Children.Clear();
        AddAction("Go to message", async () => await GoToMessageAsync(chat, pin.MessageKey));
        if (CanUnpin(chat, pin)) AddAction("Unpin", () => Unpin(chat, pin), danger: true);
        AddAction("Back to the pins", () => ShowPinnedMessages(chat));
        ActionPanel.IsVisible = true;
    }
}
