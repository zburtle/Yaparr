using Avalonia.Controls;
using Yaparr.Chat;

namespace Yaparr.Desktop;

// "Is typing…" under a conversation's name in the list, and the beacon sent while you type (see ChatNode.TypingIndicators).
public partial class MainWindow
{
    private void SetUpRelaying()
    {
        RelayItem.IsChecked = _settings.RelayForOthers;
        RelayItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.RelayForOthers = RelayItem.IsChecked == true;
            if (_node != null) _node.RelayForOthers = _settings.RelayForOthers;
            _data.SaveSettings(_settings);
        };
        FriendRelayItem.IsChecked = _settings.RelayForFriends;
        FriendRelayItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.RelayForFriends = FriendRelayItem.IsChecked == true;
            if (_node != null) _node.RelayForFriends = _settings.RelayForFriends;
            _data.SaveSettings(_settings);
        };
    }

    private void SetUpTyping()
    {
        TypingItem.IsChecked = _settings.TypingIndicators;
        TypingItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.TypingIndicators = TypingItem.IsChecked == true;
            if (_node != null) _node.TypingIndicators = _settings.TypingIndicators;
            _data.SaveSettings(_settings);
        };
        InputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty || string.IsNullOrEmpty(InputBox.Text) || _selected is not { } conv) return;
            // The node sends at most once every few seconds, so calling it for each key is fine.
            if (conv.IsRoom) { foreach (var (room, c) in _roomConversations) if (c == conv) room.SendTyping(); }
            else if (conv.PeerId != null && _node != null && _directConversations.TryGetValue(new Yaparr.Identity.PeerId(conv.PeerId), out var c2) && c2 == conv)
                _node.GetDirectChat(new Yaparr.Identity.PeerId(conv.PeerId)).SendTyping();
        };
    }

    private static void ShowTyping(ConversationVm conv, ChatRoom room) =>
        conv.SetTyping(room.Typing.Select(p => p.DisplayName).ToList());
}
