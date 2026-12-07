using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Profile pictures: showing everyone's when they arrive. Yours is chosen in your profile (ProfileDialog).
public partial class MainWindow
{
    // A picture arrived or changed: the lists and the messages of that person show it.
    private void OnAvatarChanged(PeerId account)
    {
        if (_node == null) return;
        if (account == _node.AccountId) ShowOwnName(_node.DisplayName);
        RefreshPeers();
        if (_directConversations.TryGetValue(account, out var direct)) direct.AvatarChanged();
        string id = account.Value;
        foreach (var conv in _roomConversations.Values.Concat(_directConversations.Values))
            foreach (var message in conv.AllMessages)
                if (message.Account == id || message.IsMine && account == _node.AccountId) message.AvatarChanged();
        foreach (var conv in _roomConversations.Values)
            foreach (var member in conv.VoiceMembers)
                if (member.Account == id) member.AvatarChanged();
    }
}
