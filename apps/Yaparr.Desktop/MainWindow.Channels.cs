using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Yaparr.Chat;

namespace Yaparr.Desktop;

// A room's text and voice channels, listed under it in the room list (grouped text and voice, folded with the arrow on the room). A
// text channel shows its messages; a voice channel joins it. The owner and the admins add, rename and remove channels.
public partial class MainWindow
{
    // Makes the buttons match the room: its channels, whether you may change them, and who is in each voice channel.
    private void RefreshChannels(ConversationVm conv, ChatRoom room)
    {
        conv.SetChannels(room.Channels);
        conv.ShowChannels = room.Owner != null;
        conv.CanManageChannels = room.MyRole >= RoomRole.Admin;
        conv.IsOwner = room.MyRole == RoomRole.Owner;
        // A voice channel that is removed while you are in it sends you out of voice.
        if (_voiceConv == conv && _voice is { } session && room.Channels.All(c => c.Id != session.ChannelId))
        {
            LeaveVoiceCore();
            StatusText.Text = "The voice channel you were in was removed.";
        }
        UpdateVoiceChannels(conv, room);
        // The channel that was on show last time, once it is known; not while you are looking at the room.
        if (conv != _selected) RestoreChannel(conv, room);
        ApplyChannelLayout(conv, room);
        if (conv == _selected) UpdateComposer();
    }

    // The people in each voice channel and the one you are in.
    private void UpdateVoiceChannels(ConversationVm conv, ChatRoom room)
    {
        var people = room.VoiceParticipants;
        string? mine = _voiceConv == conv ? _voice?.ChannelId : null;
        foreach (var channel in conv.Channels.Where(c => c.IsVoice))
        {
            channel.People = people.Count(p => p.Channel == channel.Id);
            channel.Mine = mine == channel.Id;
            var wanted = people.Where(p => p.Channel == channel.Id).Select(p => conv.VoiceMembers.FirstOrDefault(m => m.Id == p.Peer.Id.Value)).OfType<VoiceMemberVm>().ToList();
            if (!channel.Members.SequenceEqual(wanted))
            {
                channel.Members.Clear();
                foreach (var member in wanted) channel.Members.Add(member);
            }
        }
    }

    // The message box says where a message will go.
    private void UpdateComposer()
    {
        // The words stay out of the way of the November 10th ship while she sails along the box.
        InputBox.PlaceholderText = InputShip.IsVisible ? "" : ComposerPlaceholder();
        ShowTimer();
        UpdateChatEmptyHint();   // it names the channel
    }

    // The timer button shows the choice for the channel (or chat) that is open: a clock, with its length when one is set.
    private void ShowTimer()
    {
        var timer = _selected?.DisappearFor(_selected.IsRoom ? _selected.CurrentChannel : null);
        // A clock line-icon, with the length beside it when one is set.
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        row.Children.Add(new Avalonia.Controls.Shapes.Path { Classes = { "ic" }, Data = Avalonia.Media.Geometry.Parse("M8,1.8 A6.2,6.2 0 1 0 8,14.2 A6.2,6.2 0 1 0 8,1.8 M8,4.8 V8 L10.2,9.6") });
        if (timer != null) row.Children.Add(new TextBlock { Text = Disappearing.Short(timer.Value), FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
        TimerButton.Content = row;
        ToolTip.SetTip(TimerButton, timer == null
            ? "Disappearing messages: off. Click to make what you write here disappear after 1 hour, 1 day or 1 week."
            : $"What you write here disappears after {Disappearing.Name(timer)} (click to change). Apps that follow the rules remove it; a changed app or a screenshot can keep it.");
    }

    private void Timer_Click(object? sender, RoutedEventArgs e)
    {
        if (_selected is not { } conv) return;
        string? channel = conv.IsRoom ? conv.CurrentChannel : null;
        conv.SetDisappear(channel, Disappearing.Next(conv.DisappearFor(channel)));
        ShowTimer();
        StatusText.Text = conv.DisappearFor(channel) is { } t ? $"New messages here disappear after {Disappearing.Name(t)}." : "New messages here no longer disappear.";
    }

    private string ComposerPlaceholder() =>
        BannedFromShownRoom ? "You are banned from this room" :
        _selected is { IsRoom: true, ShowChannels: true } conv ? $"Message #{conv.CurrentChannelName}" : "Write a message";

    private (ConversationVm Conv, ChatRoom Room)? OpenRoom()
    {
        if (_selected is not { IsRoom: true } conv) return null;
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        return room == null ? null : (conv, room);
    }

    // The room a channel button under it in the list belongs to, which need not be the one that is open.
    private (ConversationVm Conv, ChatRoom Room)? RoomOf(ChannelVm channel)
    {
        foreach (var (room, conv) in _roomConversations)
            if (conv.Channels.Contains(channel)) return (conv, room);
        return null;
    }

    private void Channel_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChannelVm channel } || RoomOf(channel) is not var (conv, room)) return;
        if (_selected != conv) SelectConversation(conv);
        if (channel.IsVoice)
        {
            JoinVoiceIn(conv, room, channel.Id);
            return;
        }
        OpenTextChannel(conv, room, channel.Id);
    }

    private void ToggleChannels_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ConversationVm conv }) return;
        if (conv.ChannelsOpen) conv.ChannelsOpen = false;
        else OpenOnly(conv);
    }

    // One room has its channels unfolded at a time: unfolding one, or opening it, folds the one that was.
    private void OpenOnly(ConversationVm conv)
    {
        foreach (var other in _roomConversations.Values) other.ChannelsOpen = other == conv;
    }

    private void Channel_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Button { DataContext: ChannelVm channel } button || RoomOf(channel) is not var (conv, room)) return;
        var items = new List<Control>();
        if (channel.IsText) AddChannelChoices(items, conv, room, channel);
        if (room.MyRole < RoomRole.Admin)
        {
            if (items.Count == 0) return;
            new ContextMenu { ItemsSource = items }.Open(button);
            e.Handled = true;
            return;
        }
        if (items.Count > 0) items.Add(new Separator());
        var rename = new MenuItem { Header = "Rename…" };
        rename.Click += async (_, _) => await RenameChannelAsync(room, channel);
        items.Add(rename);
        if (!channel.IsDefault)
        {
            items.Add(CategoryMenuFor(room, channel));
            var up = new MenuItem { Header = "Move up" };
            up.Click += (_, _) => MoveChannel(room, channel, up: true);
            var down = new MenuItem { Header = "Move down" };
            down.Click += (_, _) => MoveChannel(room, channel, up: false);
            items.Add(up);
            items.Add(down);
            var delete = new MenuItem { Header = "Delete" };
            delete.Click += async (_, _) => await DeleteChannelAsync(room, channel);
            items.Add(delete);
        }
        new ContextMenu { ItemsSource = items }.Open(button);
        e.Handled = true;
    }

    private void MoveChannel(ChatRoom room, ChannelVm channel, bool up)
    {
        try { room.MoveChannel(channel.Id, up); }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { StatusText.Text = ex.Message; }
    }

    private async Task RenameChannelAsync(ChatRoom room, ChannelVm channel)
    {
        var name = await PromptDialog.AskAsync(this, "A new name for the channel:", channel.Name);
        if (string.IsNullOrWhiteSpace(name) || name == channel.Name) return;
        try { room.RenameChannel(channel.Id, name); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException) { StatusText.Text = ex.Message; }
    }

    private async Task DeleteChannelAsync(ChatRoom room, ChannelVm channel)
    {
        var text = channel.IsText
            ? $"Delete the channel \"{channel.Name}\" for everyone? Its messages stay on people's computers for a few days but are no longer shown."
            : $"Delete the voice channel \"{channel.Name}\" for everyone? Anyone in it is moved out.";
        if (!await Dialogs.ConfirmAsync(this, "Delete channel", text, "Delete", "Keep")) return;
        try { room.DeleteChannel(channel.Id); }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException) { StatusText.Text = ex.Message; }
    }

    private void NewTextChannel_Click(object? sender, RoutedEventArgs e) => _ = NewChannelAsync(sender, ChannelKind.Text);

    private void NewVoiceChannel_Click(object? sender, RoutedEventArgs e) => _ = NewChannelAsync(sender, ChannelKind.Voice);

    private async Task NewChannelAsync(object? sender, ChannelKind kind)
    {
        if (sender is not Control { DataContext: ConversationVm conv }) return;
        var room = _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key;
        if (room == null) return;
        var name = await PromptDialog.AskAsync(this, kind == ChannelKind.Text ? "A name for the new text channel:" : "A name for the new voice channel:", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        try { room.CreateChannel(name, kind); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { StatusText.Text = ex.Message; }
    }
}
