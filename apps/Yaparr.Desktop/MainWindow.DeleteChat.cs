using Avalonia.Interactivity;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Deleting a direct chat (the menu of a chat in the sidebar): the chat and its history go, here and on your other devices. The other person keeps theirs; a message
// from them afterwards brings the chat back with only what is new.
public partial class MainWindow
{
    private async void DeleteChat_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null || _selected is not { IsRoom: false, IsNotes: false, PeerId: { } id } conv) return;
        var name = _node.GetDirectChat(new PeerId(id)).DisplayName;
        var answer = await Dialogs.ConfirmAsync(this, "Delete chat",
            $"Delete your chat with {name} and all its messages? It goes from all your devices, and it cannot be undone.\n\n" +
            $"{name} keeps their copy. If they send you a message, the chat starts again with only what is new.", yes: "Delete", no: "Cancel");
        if (!answer || _node == null) return;
        if (_node.DeleteDirectChat(new PeerId(id))) StatusText.Text = $"Deleted the chat with {name}.";
        // The node raises DirectChatDeleted, which takes it off the list; this is for a chat it no longer knew.
        RemoveDirectConversation(new PeerId(id));
    }

    // A chat was deleted, here or on another of your devices.
    private void OnDirectChatDeleted(DirectChat chat) => UI(() => RemoveDirectConversation(chat.PeerId));

    private void RemoveDirectConversation(PeerId person)
    {
        ConversationVm? conv;
        lock (_directConversations) if (!_directConversations.Remove(person, out conv)) return;
        _conversations.Remove(conv);
        _notificationLog.RemoveChat(person.Value);
        if (_settings.LastConversation == "chat:" + person.Value) { _settings.LastConversation = null; _channelChoiceDirty = true; }
    }
}
