using Yaparr.Chat;

namespace Yaparr.AndroidApp;

// Making, renaming, moving and removing a room's text and voice channels, for its owner and admins, with the same rules as the computer (the room itself refuses anyone else).
// Reached from the room's menu (⋮, Manage channels); everything is in the bottom sheet the menu uses.
public partial class MainView
{
    private static bool CanManageChannels(Chat chat) => chat.Room is { MyRole: >= RoomRole.Admin };

    private void ShowManageChannels(Chat chat)
    {
        if (chat.Room is not { } room) return;
        ActionTitle.Text = "Channels";
        ActionList.Children.Clear();
        AddAction("New text channel", () => NewChannel(chat, ChannelKind.Text));
        AddAction("New voice channel", () => NewChannel(chat, ChannelKind.Voice));
        foreach (var channel in room.Channels.OrderBy(c => c.Kind == ChannelKind.Voice))
        {
            var chosen = channel;
            AddAction((chosen.Kind == ChannelKind.Voice ? "🔊 " : "# ") + chosen.Name, () => ShowChannelActions(chat, chosen));
        }
        ActionPanel.IsVisible = true;
    }

    // What can be done with one channel. The first text and voice channels can only be renamed.
    private void ShowChannelActions(Chat chat, ChannelInfo channel)
    {
        ActionTitle.Text = channel.Name;
        ActionList.Children.Clear();
        AddAction("Rename", () => AskText("A new name for the channel:", channel.Name, name =>
        {
            if (name != channel.Name) ChangeChannels(chat, room => room.RenameChannel(channel.Id, name));
        }));
        if (channel.Id is not (RoomChannels.DefaultText or RoomChannels.DefaultVoice))
        {
            AddAction("Move up", () => ChangeChannels(chat, room => room.MoveChannel(channel.Id, up: true)));
            AddAction("Move down", () => ChangeChannels(chat, room => room.MoveChannel(channel.Id, up: false)));
            AddAction("Delete", () => Ask(channel.Kind == ChannelKind.Text
                    ? $"Delete the channel \"{channel.Name}\" for everyone? Its messages stay on people's devices for a few days but are no longer shown."
                    : $"Delete the voice channel \"{channel.Name}\" for everyone? Anyone in it is moved out.",
                "Delete", () => { ChangeChannels(chat, room => room.DeleteChannel(channel.Id)); return Task.CompletedTask; }), danger: true);
        }
        ActionPanel.IsVisible = true;
    }

    private void NewChannel(Chat chat, ChannelKind kind) =>
        AskText(kind == ChannelKind.Text ? "A name for the new text channel:" : "A name for the new voice channel:", "", name => ChangeChannels(chat, room => room.CreateChannel(name, kind)));

    // Runs a change to the room's channels; what is wrong with it (a name that will not do, no longer an admin) shows in the chat.
    private void ChangeChannels(Chat chat, Action<ChatRoom> change)
    {
        if (chat.Room is not { } room) return;
        try { change(room); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException) { ShowChatNote(chat, ex.Message); }
    }
}
