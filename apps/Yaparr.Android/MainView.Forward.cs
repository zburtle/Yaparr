using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Forward…, in the long-press menu of a message, as on the computer: sends a copy of its words or its picture to another room's text channel or another
// chat, picked from a sheet. The copy is your message, with a first line saying whose it was. That chat or channel then opens, as if you had gone there and
// sent it yourself, and what you were writing in either place stays where it was (MainView.Reading.cs).
public partial class MainView
{
    /// <summary>
    /// A message can be forwarded when it has words or a picture that is on this phone: not a poll, an invite or a file offer. Nor someone else's message
    /// that is set to disappear: they chose that it should not be kept.
    /// </summary>
    internal static bool CanForward(Line line) =>
        !line.IsMarker && !line.HasPoll && line.Invite == null && line.Friend == null && !line.HasFile
        && (line.Mine || line.DisappearAfter == null)
        && (line.HasPlainText || line.HasPicture);

    /// <summary>What the copy says: a line naming whose message it was, then its words.</summary>
    internal static string ForwardedText(Line line) =>
        (line.Mine ? "↪ Forwarded" : "↪ Forwarded from " + line.Who) + (line.Text.Length > 0 ? "\n" + line.Text : "");

    // The places to forward to, the chats used lately first: each text channel of a room (or the room, when it has one channel), and each direct chat.
    private void ShowForward(Chat from, Line line)
    {
        if (_session is not { } session) return;
        ActionTitle.Text = "Forward to";
        ActionList.Children.Clear();
        foreach (var chat in session.Chats.OrderByDescending(c => c.LastActivity))
        {
            session.ShowBan(chat);
            if (chat.Banned) continue;   // banned there: nobody would get it
            var channels = chat.IsRoom ? chat.EveryChannel : new List<ChannelChip>();
            if (channels.Count <= 1) AddAction(chat.Title, () => _ = ForwardAsync(line, chat, null));
            else
                foreach (var channel in channels)
                    AddAction(chat.Title + "  #" + channel.Name, () => _ = ForwardAsync(line, chat, channel.Id));
        }
        ActionPanel.IsVisible = true;
    }

    private async Task ForwardAsync(Line line, Chat to, string? channel)
    {
        if (_session is not { } session) return;
        // Go there first: a room sends to the channel on show, and you see what you sent arrive.
        OpenChat(to);
        if (channel != null && to.CurrentChannel != channel)
        {
            session.SelectChannel(to, channel);
            ScrollToEnd();
        }
        if (_current != to) return;
        var text = ForwardedText(line);
        try
        {
            if (line.HasPicture && session.PictureBytes(line) is { } picture)
                await session.SendPictureAsync(to, picture, line.Attachment?.FileName ?? "picture.jpg", text);
            else await session.SendAsync(to, text);
            ShowChatNote(to, "Forwarded");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            ShowChatNote(to, "Could not forward it: " + ex.Message);
        }
    }
}
