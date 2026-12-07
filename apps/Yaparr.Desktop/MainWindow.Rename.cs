namespace Yaparr.Desktop;

// Showing your name, and other people's new names. Your own is changed in your profile (MainWindow.Profile.cs).
public partial class MainWindow
{
    // Your name appears in the title bar and in the profile header at the top left, with its coloured initial.
    private void ShowOwnName(string name)
    {
        // Where the menu row is the title bar, the name of the app is shown in the middle of it, and the window has no title of its own to draw.
        Title = MenuRowIsTitleBar ? "" : $"Yaparr — {name}";
        NameText.Text = name;
        // A long name wraps onto a second line and is cut after that; the tooltip always has it whole.
        Avalonia.Controls.ToolTip.SetTip(ProfileButton, $"{name}\nYour profile: picture, name, status and peer ID");
        var picture = _node == null ? null : AvatarPictures.For(_node.AccountId.Value);
        ProfileInitial.Text = picture != null ? "" : Avatars.Initial(name);
        ProfileAvatar.Background = picture ?? Avatars.BrushFor(name);
    }

    private void OnPeerRenamed(Yaparr.Chat.PeerInfo peer)
    {
        Remember(peer);
        if (_node?.IsMyDevice(peer.Id) != true && _directConversations.TryGetValue(peer.Account, out var direct)) direct.Title = peer.DisplayName + " (direct)";
        RefreshPeers();
    }
}
