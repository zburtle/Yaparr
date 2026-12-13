using Avalonia.Interactivity;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Bans and deletions by the owner and admins of the room that is open. Everyone's app applies them; see ChatRoom.Ban.
public partial class MainWindow
{
    // Admins and the owner can ban an ordinary member of the open room, other than themselves.
    private bool CanBan(string accountId, RoomRole role) =>
        SelectedRoom is { MyRole: >= RoomRole.Admin } && role == RoomRole.Member && accountId != _node?.AccountId.Value;

    private async void BanPerson_Click(object? sender, RoutedEventArgs e)
    {
        if (PeopleList.SelectedItem is PeerVm person) await BanAsync(person.Id, person.Name);
    }

    private async void BanSender_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is MessageVm { Source: { } source }) await BanAsync(source.From.Account.Value, source.From.DisplayName);
    }

    // To the room's owner and admins, as a direct message: there is nobody else to tell.
    private async void ReportMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (_node == null || SelectedRoom is not { } room || MessageList.SelectedItem is not MessageVm { Source: { } source }) return;
        var reason = await PromptDialog.AskAsync(this,
            $"Report this message from {source.From.DisplayName} to the people who run this room. It is sent to them as a direct message. Why? (optional)", title: "Report message");
        if (reason == null) return;
        var result = await RoomReport.SendAsync(_node, room, source, reason);
        foreach (var (to, id) in result.Sent)
        {
            ConversationVm? told;
            lock (_directConversations) _directConversations.TryGetValue(to, out told);
            // A chat that is not listed yet reads its history, which holds the report already.
            if (told == null) _ = AddDirect(_node.GetDirectChat(to));
            else told.Add(new MessageVm(DateTimeOffset.Now, _node.DisplayName, result.Text, isMine: true, id: id) { Key = ChatMessage.KeyOf(_node.Id, id) });
        }
        StatusText.Text = result.Notice;
    }

    private async Task BanAsync(string accountId, string name)
    {
        if (SelectedRoom is not { } room) return;
        var proceed = await Dialogs.ConfirmAsync(this, "Ban " + name,
            $"Ban {name} from this room? Everyone's Yaparr will stop showing their messages, voice and sounds, and stop sending them anything. They still hold the room's invite, so this does not lock them out: they can come back under a new identity. You can unban them later from the People list.",
            "Ban", "Cancel");
        if (!proceed) return;
        try
        {
            room.Ban(new PeerId(accountId), name);
            StatusText.Text = $"Banned {name} from this room.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { StatusText.Text = ex.Message; }
    }

    // The owner of the room removed this person from it: the room goes from the list, as when they leave it themselves, and they are told. Nothing keeps them
    // out; they come back with the invite.
    private async Task OnRemovedFromRoomAsync(ConversationVm conv)
    {
        try
        {
            if (_voiceConv == conv) LeaveVoiceCore();
            string title = conv.Title;
            await LeaveConversationAsync(conv);
            StatusText.Text = $"The owner removed you from {title}.";
            await Dialogs.MessageAsync(this, "Removed from room", $"The owner of \"{title}\" removed you from the room. You are not banned: to come back, open the room's invite again.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { StatusText.Text = "Removed from the room, but leaving it did not finish cleanly: " + ex.Message; }
    }

    // The owner takes the person selected in the People list out of the open room, without banning them.
    private async void RemoveFromRoom_Click(object? sender, RoutedEventArgs e)
    {
        if (PeopleList.SelectedItem is not PeerVm person || SelectedRoom is not { } room) return;
        var proceed = await Dialogs.ConfirmAsync(this, "Remove " + person.Name,
            $"Remove {person.Name} from this room? They disappear from everyone's list of people, and their Yaparr leaves the room if they are on now. This is not a ban: nothing keeps them out, and they are back as soon as they open the room's invite again. To keep someone out, ban them.",
            "Remove", "Cancel");
        if (!proceed) return;
        try
        {
            room.RemoveFromRoom(new PeerId(person.Id), person.Name);
            StatusText.Text = $"Removed {person.Name} from this room.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { StatusText.Text = ex.Message; }
    }

    // The owner takes someone out of the voice channel, without banning them. The right-click menu of a person in the voice list.
    private async void KickFromVoice_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Avalonia.Controls.Control)?.DataContext is not VoiceMemberVm member) return;
        var room = _roomConversations.FirstOrDefault(kv => kv.Value.VoiceMembers.Contains(member)).Key;
        if (room == null) return;
        var proceed = await Dialogs.ConfirmAsync(this, "Kick " + member.Name,
            $"Kick {member.Name} from voice? Their call ends and they are taken off the list of people in voice. This is not a ban: they stay in the room and can join voice again whenever they like.",
            "Kick", "Cancel");
        if (!proceed) return;
        try
        {
            room.KickFromVoice(new PeerId(member.Account.Length > 0 ? member.Account : member.Id));
            StatusText.Text = $"Kicked {member.Name} from voice.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { StatusText.Text = ex.Message; }
    }

    private void UnbanPerson_Click(object? sender, RoutedEventArgs e)
    {
        if (PeopleList.SelectedItem is not PeerVm { BannedHere: true } person || SelectedRoom is not { } room) return;
        try
        {
            room.Unban(new PeerId(person.Id));
            StatusText.Text = $"Unbanned {person.Name}.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { StatusText.Text = ex.Message; }
    }

    /// <summary>Whether this account is banned from the room on show: what it wrote there would reach nobody.</summary>
    private bool BannedFromShownRoom => _node != null && SelectedRoom is { } room && room.IsBanned(_node.AccountId);

    // The message box and the buttons beside it work when a chat is open that can be written in.
    private void UpdateCanWrite()
    {
        bool can = _selected != null && !BannedFromShownRoom;
        InputBox.IsEnabled = SendButton.IsEnabled = PlusButton.IsEnabled = TimerButton.IsEnabled = can;
        if (!can) PlusPopup.IsOpen = false;
        UpdateComposer();
    }

    /// <summary>Notes to self, when it is the conversation on show.</summary>
    private DirectChat? SelectedNotes => _node != null && _selected != null && _directConversations.TryGetValue(_node.AccountId, out var notes) && notes == _selected ? _node.NotesChat : null;

    private async void DeleteNote_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is not MessageVm { Id: { } id } message || SelectedNotes is not { } chat || _selected is not { } conv) return;
        if (!await Dialogs.ConfirmAsync(this, "Delete note", "Delete this note? It is deleted on all your devices and cannot be brought back.", "Delete", "Keep")) return;
        if (chat.DeleteNote(id)) conv.Drop(new HashSet<string> { id });
    }

    private async void DeleteMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is not MessageVm { Key: { } key } || SelectedRoom is not { } room) return;
        var proceed = await Dialogs.ConfirmAsync(this, "Delete message", "Delete this message for everyone in the room? It disappears from the history of every member who is online and honest, and cannot be brought back. This is best effort: someone who was offline, or whose app keeps what it saw, may still have it.", "Delete", "Keep");
        if (!proceed) return;
        try { room.DeleteMessage(key); }
        catch (Exception ex) when (ex is InvalidOperationException) { StatusText.Text = ex.Message; }
    }
}
