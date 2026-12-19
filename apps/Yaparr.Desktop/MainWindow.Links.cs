using Avalonia.Controls;
using Avalonia.Interactivity;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Yaparr links: yaparr://join/<invite> and yaparr://chat/<peer id>, which the operating system opens in this app, and the
// https://yaparr.com/join#<invite> and /chat#<peer id> forms that are shared. A link never acts on its own: the person is
// asked first, because joining a room or starting a chat lets the other side see their IP address.
public partial class MainWindow
{
    private const int MaxWaitingLinks = 4;
    private readonly Queue<DeepLink> _waitingLinks = new();
    private LinkChannel? _links;
    private bool _linksReady, _handlingLink;

    // Called once the account is known. Links that arrive before the rooms are back wait until they are.
    private void StartLinks()
    {
        StartUpdateWatch();
        StartAutoBackup();
        StartViewing();
        if (Program.StartupLink is { } first) _waitingLinks.Enqueue(first);
        ListenForOtherCopies();
        ListenForMacLinks();
    }

    // On a Mac a click on a yaparr:// link reaches the program as an Apple Event, never as a command line argument (so Program.Main sees nothing, whether the
    // program is running or is being started by the click). Avalonia hands it over as a protocol activation.
    private bool _macLinksHeard;

    private void ListenForMacLinks()
    {
        if (!OperatingSystem.IsMacOS() || _macLinksHeard) return;
        if (Avalonia.Application.Current?.TryGetFeature(typeof(Avalonia.Controls.ApplicationLifetimes.IActivatableLifetime)) is not Avalonia.Controls.ApplicationLifetimes.IActivatableLifetime lifetime) return;
        _macLinksHeard = true;
        lifetime.Activated += (_, e) =>
        {
            if (e is Avalonia.Controls.ApplicationLifetimes.ProtocolActivatedEventArgs { Uri: { } uri } && DeepLink.Parse(uri.ToString()) is { } link) UI(() => { QueueLink(link); });
        };
    }

    // Also while the app lock is asking, so that a second start brings this window up instead of running beside it.
    private void ListenForOtherCopies() =>
        _links ??= LinkChannel.Listen(LinkChannel.NameFor(_data.Directory), line =>
        {
            if (line == LinkChannel.ShowLine) UI(ShowFromTray);
            else if (line.StartsWith(LinkChannel.VersionPrefix, StringComparison.Ordinal))
            {
                // The copy that was just started is newer than this one: an update was installed while this one ran.
                if (Version.TryParse(line[LinkChannel.VersionPrefix.Length..].Trim(), out var started) && started > Updater.CurrentVersion)
                    UI(() => { if (_settings != null) _ = OfferRestartAsync($"Yaparr {started} was installed, but this window is still the older {Updater.CurrentVersion.ToString(3)}."); });
            }
            else if (DeepLink.Parse(line) is { } link) UI(() => { QueueLink(link); });
        });

    private void QueueLink(DeepLink link)
    {
        if (_waitingLinks.Count < MaxWaitingLinks) _waitingLinks.Enqueue(link);
        if (_linksReady) _ = HandleWaitingLinksAsync();
    }

    private async Task HandleWaitingLinksAsync()
    {
        if (_handlingLink) return;
        _handlingLink = true;
        try
        {
            while (_waitingLinks.Count > 0 && _node != null)
            {
                var link = _waitingLinks.Dequeue();
                ShowFromTray();
                if (link.Kind == DeepLinkKind.Join) await JoinWithKeyAsync(RoomKey.Parse(link.Value), fromLink: true);
                else if (link.Kind == DeepLinkKind.BackupSignIn) await SignInFromLinkAsync(link);
                else if (link.Kind == DeepLinkKind.SignedIn) { if (link.TryGetSignedIn(out var signedCode, out var signedState)) BrowserSignIn.Deliver(signedCode, signedState); }
                else await ChatFromLinkAsync(new PeerId(link.Value));
            }
        }
        finally { _handlingLink = false; }
    }

    // An invite as pasted: the bare key, or a link that carries it.
    private static RoomKey ParseInvite(string text) =>
        DeepLink.Parse(text) is { Kind: DeepLinkKind.Join } link ? RoomKey.Parse(link.Value) : RoomKey.Parse(text.Trim());

    private ConversationVm? FindRoom(RoomKey key) =>
        _roomConversations.Values.FirstOrDefault(c => c.Invite != null && RoomIdOf(c.Invite) == key.RoomId);

    // Joins the room a key opens, after asking when it came from a link. The same room under a newer key just takes the key.
    // Returns whether you are in the room afterwards (joined now, or already in it). invitedBy and roomName say who asked and what the room is called, when a person invited you.
    private async Task<bool> JoinWithKeyAsync(RoomKey key, bool fromLink, string? invitedBy = null, string? roomName = null, bool group = false)
    {
        if (_settings.PrivateRooms.FirstOrDefault(r => r.Key == key.ToString() || RoomIdOf(r.Key) == key.RoomId) is { } have)
        {
            if (key.Epoch > EpochOf(have.Key) && _node != null)
            {
                if (fromLink && !await Dialogs.ConfirmAsync(this, "New room key",
                        $"This {(invitedBy != null ? "invitation" : "link")} has a newer key for \"{have.Label}\", which you are already in. Use it?", "Use it", "Cancel"))
                    return false;
                await _node.JoinRoomAsync(key, have.Label);
                StatusText.Text = "Your key for that room is now the new one.";
                return true;
            }
            if (fromLink)
            {
                if (FindRoom(key) is { } conv) SelectConversation(conv);
                StatusText.Text = "You are already in that room.";
            }
            else await Dialogs.MessageAsync(this, "Yaparr", "You are already in that room.");
            return true;
        }

        if (group && invitedBy != null)
        {
            // A group chat: no name to choose (it is the people in it, and can be changed later like a room's).
            if (!await Dialogs.ConfirmAsync(this, "Join group chat",
                    $"{invitedBy} added you to a group chat: \"{roomName}\".\n\nOnce you join, the others in it can see your IP address, and anyone in it can invite more people. Only join if you trust them.", "Join", "Cancel"))
                return false;
            if (GroupChats.Mark(_settings, key.RoomId)) _data.SaveSettings(_settings);
            await JoinKeyedRoomAsync(roomName is { Length: > 0 } ? roomName : "Group chat", key, persist: true, group: true);
            return true;
        }

        var ask = invitedBy != null
            ? $"{invitedBy} invited you to \"{roomName}\".\n\nOnce you join, the other members can see your IP address, and anyone with the invite can join too. Only join if you trust them."
            : "A link is asking you to join a room.\n\nOnce you join, the other members can see your IP address, and anyone with the link can join too. Only join if you trust whoever sent it.";
        if (fromLink && !await Dialogs.ConfirmAsync(this, "Join room", ask, "Join", "Cancel"))
            return false;

        var label = await PromptDialog.AskAsync(this, "A name for this room (only you see it):", roomName is { Length: > 0 } ? roomName : "Room");
        if (string.IsNullOrWhiteSpace(label)) return false;
        await JoinKeyedRoomAsync(label, key, persist: true);
        return true;
    }

    private async Task ChatFromLinkAsync(PeerId id)
    {
        if (_node == null) return;
        if (id.Value == _node.AccountId.Value || id.Value == _node.Id.Value)
        {
            StatusText.Text = "That link is for your own ID.";
            return;
        }
        ConversationVm? existing;
        lock (_directConversations) _directConversations.TryGetValue(id, out existing);
        // A link to a person (or a tap of their phone) is a friend request: friends and those you have asked just open the chat.
        var state = Friends.StateOf(_settings, id.Value);
        if (state is FriendStates.Friends or FriendStates.Asked)
        {
            if (existing != null) SelectConversation(existing); else await OpenDirectAsync(id);
            if (state == FriendStates.Asked) StatusText.Text = $"You have asked {FriendName(id.Value)} already; they have not answered yet.";
            return;
        }
        var name = FriendName(id.Value);
        var question = state == FriendStates.AskedYou
            ? $"{name} has asked to be your friend, and this link is for them.\n\nAccept and you are friends. They will be able to see your IP address."
            : $"A link is asking you to send {name} a friend request.\n\nThey will be able to see your IP address, and you are friends once they accept. Only continue if you trust whoever sent it.";
        if (!await Dialogs.ConfirmAsync(this, "Add friend", question, state == FriendStates.AskedYou ? "Accept" : "Send request", "Cancel"))
            return;
        await AskToBeFriendsAsync(id);
        lock (_directConversations) _directConversations.TryGetValue(id, out existing);
        if (existing != null) SelectConversation(existing);
    }

    // The room key on show copies when it is clicked, like the peer ID at the top left.
    private void RoomKey_PointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left) CopyInvite_Click(sender, new RoutedEventArgs());
    }

    private async void CopyInviteLink_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected?.Invite is not { } invite) return;
        StatusText.Text = await Dialogs.CopyAsync(this, DeepLink.RoomLink(invite))
            ? "Invite link copied. Anyone who has it can join this room, so share it carefully."
            : "Couldn't copy: another program is using the clipboard. Try again.";
    }

    private async void CopyChatLink_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected?.PeerId is not { } id) return;
        StatusText.Text = await Dialogs.CopyAsync(this, DeepLink.ChatLink(id))
            ? "A link to add them as a friend was copied to the clipboard."
            : "Couldn't copy: another program is using the clipboard. Try again.";
    }
}
