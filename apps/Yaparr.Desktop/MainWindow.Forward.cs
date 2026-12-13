using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Yaparr.Chat;

namespace Yaparr.Desktop;

// Forward…, in the menu of a message: sends a copy of its words or its picture to another room's text channel or another chat, picked in a palette
// like the channel switcher's (Ctrl+K). The copy is your message, with a first line saying whose it was. That chat or channel then opens, as if you had
// gone there and sent it yourself, and what you were writing in either place stays where it was (MainWindow.Reading.cs).
public partial class MainWindow
{
    /// <summary>Where a message can be forwarded to: a text channel of a room (Room and Channel set), or a direct chat.</summary>
    public sealed record ForwardTarget(ConversationVm Conv, ChatRoom? Room, string? Channel, string Name, string Where, long LastActive, bool IsHere)
    {
        public string Text => Where.Length > 0 ? Name + "   " + Where : Name;
        public string Haystack => (Name + " " + Where).ToLowerInvariant();
    }

    /// <summary>
    /// A message can be forwarded when it has words or a picture that is on this computer: not a notice, a poll, an invite or a file offer. Nor
    /// someone else's message that is set to disappear: they chose that it should not be kept.
    /// </summary>
    internal static bool CanForward(MessageVm m) =>
        !m.IsSystem && !m.IsMarker && m.Poll == null && m.Invite == null && m.Friend == null && m.File == null
        && (m.IsMine || m.DisappearAfter == null)
        && (m.HasPlainText || m.Image is { Length: > 0 });

    /// <summary>What the copy says: a line naming whose message it was, then its words.</summary>
    internal static string ForwardedText(MessageVm m) =>
        (m.IsMine ? "↪ Forwarded" : "↪ Forwarded from " + m.Sender) + (m.Text.Length > 0 ? "\n" + m.Text : "");

    /// <summary>The places listed for what was typed: every word somewhere in the name or the room's; with nothing typed, the ones used lately first, where you are now last.</summary>
    internal static List<ForwardTarget> ForwardMatches(IEnumerable<ForwardTarget> all, string? typed)
    {
        var words = Palette.Words(typed);
        return all.Where(t => words.All(w => t.Haystack.Contains(w)))
            .OrderBy(t => t.IsHere).ThenByDescending(t => t.LastActive).ToList();
    }

    private List<ForwardTarget> ForwardTargets()
    {
        var targets = new List<ForwardTarget>();
        foreach (var (room, conv) in _roomConversations)
        {
            if (_node != null && room.IsBanned(_node.AccountId)) continue;   // banned there: nobody would get it
            var texts = conv.Channels.Where(c => c.IsText).ToList();
            if (texts.Count == 0)
                targets.Add(new ForwardTarget(conv, room, conv.CurrentChannel, conv.Title, "", conv.LastActivity.ToUnixTimeMilliseconds(), conv == _selected));
            foreach (var c in texts)
                targets.Add(new ForwardTarget(conv, room, c.Id, "#" + c.Name, conv.Title, conv.ChannelLastActivity(c.Id),
                    conv == _selected && c.Id == conv.CurrentChannel));
        }
        foreach (var conv in _directConversations.Values)
            targets.Add(new ForwardTarget(conv, null, null, conv.Title, "", conv.LastActivity.ToUnixTimeMilliseconds(), conv == _selected));
        return targets;
    }

    private async void Forward_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is not MessageVm message || !CanForward(message) || _node == null) return;
        var all = ForwardTargets();
        var target = await Palette.AskAsync(this, "Forward", "Forward to a room, channel or chat…", typed => ForwardMatches(all, typed),
            t => new TextBlock { Text = t?.Text ?? "", VerticalAlignment = VerticalAlignment.Center });
        if (target == null) return;

        // Go there first: a room sends to the channel on show, and you see what you sent arrive.
        if (target.Room != null && target.Channel != null) OpenTextChannel(target.Conv, target.Room, target.Channel);
        else SelectConversation(target.Conv);
        if (_selected != target.Conv) return;

        var text = ForwardedText(message);
        bool sent;
        if (message.Image is { Length: > 0 } picture)
            sent = await SendPictureToAsync(target.Conv, picture, message.Attachment?.FileName ?? "picture", text, null);
        else sent = await SendForwardedWordsAsync(target.Conv, text, message);
        if (sent) StatusText.Text = "Forwarded to " + target.Text.Trim() + ".";
    }

    // Words sent as they were (their link preview and custom emoji with them), without the names they marked: nobody here was named.
    private async Task<bool> SendForwardedWordsAsync(ConversationVm conv, string text, MessageVm from)
    {
        if (_node == null) return false;
        try
        {
            var emoji = from.Emoji?.ToList() ?? new List<CustomEmoji>();
            var timer = conv.DisappearFor(conv.IsRoom ? conv.CurrentChannel : null);
            var id = await conv.Send(MessageEnvelope.Wrap(text, null, null, from.Card, emoji, disappearAfter: timer));
            conv.Add(new MessageVm(DateTimeOffset.Now, _node.DisplayName, text, isMine: true, id: id)
            {
                Channel = conv.IsRoom ? conv.CurrentChannel : null,
                Key = ChatMessage.KeyOf(_node.Id, id), Card = from.Card, Emoji = emoji.Count == 0 ? null : emoji, DisappearAfter = timer,
            });
            if (conv == _selected) ScrollToEnd();
            return true;
        }
        catch (InvalidOperationException ex)
        {
            StatusText.Text = ex.Message;
            return false;
        }
    }
}
