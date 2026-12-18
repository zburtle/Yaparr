using Avalonia.Controls;

namespace Yaparr.Desktop;

// Sounds and the flashing taskbar button, for things that happen while you are looking elsewhere.
public partial class MainWindow
{
    private UiSounds _sounds = new(() => null, null);

    private void SetUpNotifications()
    {
        _sounds = new UiSounds(() => _settings.VoiceOutput, text => _log.Write(text), () => _voice) { Enabled = _settings.SoundsEnabled };
        SoundsItem.IsChecked = _settings.SoundsEnabled;
        FlashItem.IsChecked = _settings.FlashTaskbar;
        SoundsItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.SoundsEnabled = _sounds.Enabled = SoundsItem.IsChecked == true;
            _data.SaveSettings(_settings);
        };
        FlashItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.FlashTaskbar = FlashItem.IsChecked == true;
            if (!_settings.FlashTaskbar) TaskbarFlash.Stop(this);
            _data.SaveSettings(_settings);
        };
        // Coming back to the window ends the flashing (Windows also does this itself when it is brought to the front).
        Activated += (_, _) => { TaskbarFlash.Stop(this); UpdateTaskbarBadge(); MarkNotificationsRead(_selected); };
        SetUpNotificationList();

        // The sound a new message makes, to choose from: each plays when it is picked.
        _sounds.MessageStyle = _settings.MessageSound;
        MessageSoundBox.ItemsSource = UiSounds.MessageStyles;
        MessageSoundBox.SelectedItem = UiSounds.MessageStyles.Contains(_settings.MessageSound) ? _settings.MessageSound : UiSounds.MessageStyles[0];
        MessageSoundBox.SelectionChanged += (_, _) =>
        {
            if (MessageSoundBox.SelectedItem is not string style || style == _settings.MessageSound) return;
            _settings.MessageSound = _sounds.MessageStyle = style;
            _data.SaveSettings(_settings);
            _sounds.Preview(style);
        };

        // Pop-ups in the desktop's notification area (Linux).
        PopupsItem.IsVisible = LinuxDesktop.Available || WindowsToast.Available || MacNotifier.Available;
        PopupsItem.IsChecked = _settings.DesktopPopups;
        PopupsItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.DesktopPopups = PopupsItem.IsChecked == true;
            _data.SaveSettings(_settings);
        };

        // Busy rooms: only being named, answered or written to directly makes a sound.
        MentionsOnlyItem.IsChecked = _settings.NotifyOnlyMentions;
        MentionsOnlyItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.NotifyOnlyMentions = MentionsOnlyItem.IsChecked == true;
            _data.SaveSettings(_settings);
        };

        // The number of unread messages on the taskbar button.
        TaskbarCountItem.IsChecked = _settings.TaskbarCount;
        TaskbarCountItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty) return;
            _settings.TaskbarCount = TaskbarCountItem.IsChecked == true;
            _data.SaveSettings(_settings);
            UpdateTaskbarBadge();
        };
        _conversations.CollectionChanged += (_, e) =>
        {
            if (e.NewItems != null)
                foreach (ConversationVm conv in e.NewItems)
                    conv.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ConversationVm.Unread)) UpdateTaskbarBadge(); };
            UpdateTaskbarBadge();
        };
    }

    // The total of what is unread, on the program's button in the taskbar (Windows only).
    private void UpdateTaskbarBadge()
    {
        if (_settings == null) return;
        if (LinuxDesktop.Available) { LinuxDesktop.SetUnread(_settings.TaskbarCount ? _conversations.Sum(c => c.Unread) : 0, text => _log.Write(text)); return; }
        if (!OperatingSystem.IsWindows()) return;
        if (TryGetPlatformHandle()?.Handle is not { } window || window == IntPtr.Zero) return;
        TaskbarBadge.Set(window, _settings.TaskbarCount ? _conversations.Sum(c => c.Unread) : 0);
    }

    /// <summary>
    /// A new message arrived. Tells you unless you are already looking at it: the window is active and the message is in the
    /// conversation and the text channel on show. Being named or answered has a sound of its own that nothing holds back; with
    /// "only for mentions" on, other messages in rooms are silent (direct messages still count).
    /// </summary>
    private void NotifyMessage(ConversationVm conv, MessageVm message)
    {
        bool watching = conv == _selected && IsActive && (message.Channel == null || message.Channel == conv.CurrentChannel);
        if (watching) return;
        var room = RoomFor(conv);
        // A muted room is silent: no sound, no flash, no pop-up, not even for a mention. Its messages still count as unread.
        if (room != null && (IsMuted(room) || ChannelMuted(room, message))) return;
        // Listed in the notifications as soon as it is one the system would tell you about (what it says, whether or not the sound or pop-up is on, and however long it waits below).
        // (An invitation has its own entry, with buttons: see RecordInvite.)
        if (message.Invite == null && (message.Highlight || conv.IsDirect || !_settings.NotifyOnlyMentions)) RecordNotification(conv, message);
        // Another of your devices is in use (the phone in your hand, say) but not showing this chat: you may read it there, so this one waits a little and tells you only
        // if it is still unread by then.
        if (_node is { } node && node.SiblingIsActive() && !(room != null ? node.SiblingIsViewing(room.RoomId, message.Channel, null) : false))
        {
            _ = NotifyAfterWaitAsync(conv, message);
            return;
        }
        Announce(conv, message);
    }

    /// <summary>How long a message waits before this computer tells you about it while another of your devices is in use (and not showing that chat).</summary>
    internal static readonly TimeSpan ActiveElsewhereWait = TimeSpan.FromSeconds(20);

    private async Task NotifyAfterWaitAsync(ConversationVm conv, MessageVm message)
    {
        await Task.Delay(ActiveElsewhereWait);
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            var room = RoomFor(conv);
            // Read in the meantime (here or, for a room, on another device), or this chat is now in front of you or a device of yours.
            if (conv == _selected && IsActive) return;
            if (room != null ? !(message.Channel is { } ch && Marks.IsUnread(room.RoomId, ch, message.Time.ToUnixTimeMilliseconds()))
                             : conv.Unread == 0) return;
            if (_node is { } node && (room != null ? node.SiblingIsViewing(room.RoomId, message.Channel, null) : false)) return;
            if (room != null && (IsMuted(room) || ChannelMuted(room, message))) return;
            Announce(conv, message);
        });
    }

    // The sound, the flashing and the pop-up for a message that is news: the room's own sound if it has one.
    private void Announce(ConversationVm conv, MessageVm message)
    {
        var room = RoomFor(conv);
        // Do Not Disturb (set on any of your devices) silences everything: no sound, no flash, no pop-up. Messages still count as unread and are listed.
        if (_node is { DoNotDisturb: true }) return;
        if (message.Highlight) _sounds.Mentioned();
        else if (_settings.NotifyOnlyMentions && !conv.IsDirect) return;
        else _sounds.Message(room != null && _settings.RoomSounds.TryGetValue(room.RoomId, out var style) ? style : null);
        if (_settings.FlashTaskbar && !IsActive) TaskbarFlash.Start(this);
        if (_settings.DesktopPopups && !IsActive) ShowPopup(conv, message);
    }

    // A reply typed into a pop-up: sent to that chat, in the channel the message came in, and shown in the chat. Nothing is held back if it cannot be sent: the status line says so.
    private async Task ReplyFromPopupAsync(ConversationVm conv, string text, string? channel)
    {
        if (_node == null) return;
        try
        {
            string id;
            if (RoomFor(conv) is { } room)
            {
                channel ??= conv.CurrentChannel;
                id = await (channel == Yaparr.Chat.RoomChannels.DefaultText ? room.SendAsync(text) : room.SendAsync(text, channel));
            }
            else id = await conv.Send(text);
            conv.Add(new MessageVm(DateTimeOffset.Now, _node.DisplayName, text, isMine: true, id: id)
            {
                Channel = conv.IsRoom ? channel : null,
                Key = Yaparr.Chat.ChatMessage.KeyOf(_node.Id, id),
            });
            StatusText.Text = $"Reply sent to {conv.Title}.";
        }
        catch (InvalidOperationException ex) { StatusText.Text = "Couldn't send the reply: " + ex.Message; }
    }

    private bool IsMuted(Yaparr.Chat.ChatRoom room) => _settings.MutedRooms.Contains(room.RoomId);

    private void ToggleMute_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_selected is not { } conv || RoomFor(conv) is not { } room) return;
        bool muted = !IsMuted(room);
        if (muted) _settings.MutedRooms.Add(room.RoomId); else _settings.MutedRooms.Remove(room.RoomId);
        _data.SaveSettings(_settings);
        StatusText.Text = muted ? $"\"{conv.Title}\" is muted: nothing from it makes a sound or a pop-up, not even a mention. Its messages still count as unread." : $"\"{conv.Title}\" is not muted any more.";
    }

    // The room's own message sound: "Same as every room", or one of the sounds, each of which plays when it is picked.
    private void BuildRoomSoundMenu(Avalonia.Controls.MenuItem parent, Yaparr.Chat.ChatRoom room)
    {
        parent.Items.Clear();
        _settings.RoomSounds.TryGetValue(room.RoomId, out var current);
        Avalonia.Controls.MenuItem Choice(string header, string? style)
        {
            var item = new Avalonia.Controls.MenuItem { Header = header, ToggleType = Avalonia.Controls.MenuItemToggleType.Radio, GroupName = "roomsound", IsChecked = style == current };
            item.Click += (_, _) =>
            {
                if (style == null) _settings.RoomSounds.Remove(room.RoomId); else _settings.RoomSounds[room.RoomId] = style;
                _data.SaveSettings(_settings);
                if (style != null) _sounds.Preview(style);
            };
            return item;
        }
        parent.Items.Add(Choice("Same as every room", null));
        foreach (var style in UiSounds.MessageStyles) parent.Items.Add(Choice(style, style));
    }

    private void ShowPopup(ConversationVm conv, MessageVm message)
    {
        var who = message.Highlight ? $"{message.Sender} named you in {conv.Title}" : conv.IsDirect ? message.Sender : $"{message.Sender} in {conv.Title}";
        var text = message.HasFriend ? Friends.Short(message.Friend!.Kind, false) : message.HasInvite ? $"Invited you to \"{message.Invite!.Name}\"" : message.HasFile ? "Sent a file: " + message.FileName : message.HasAttachment && !message.HasText ? "Sent a picture" : message.Text;
        text = text.Length > 140 ? text[..139] + "…" : text;
        var room = RoomFor(conv);
        // What the pop-up's buttons do (where the desktop shows them): open the chat, send a typed reply (KDE) in the channel the message came in, mute the room.
        var actions = new PopupActions(
            Open: () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { ShowFromTray(); SelectConversation(conv); }),
            Reply: reply => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = ReplyFromPopupAsync(conv, reply, message.Channel)),
            Mute: room == null ? null : () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsMuted(room)) { _settings.MutedRooms.Add(room.RoomId); _data.SaveSettings(_settings); }
                StatusText.Text = $"\"{conv.Title}\" is muted: nothing from it makes a sound or a pop-up, not even a mention. Its messages still count as unread.";
            }));
        if (LinuxDesktop.Available) LinuxDesktop.Notify(who, text, actions, t => _log.Write(t));
        else if (MacNotifier.Available) MacNotifier.Notify(who, text, t => _log.Write(t));
        else if (WindowsPopups.TryShow(room?.RoomId ?? conv.PeerId ?? conv.Title, who, text, actions, t => _log.Write(t))) { }
        else if (WindowsToast.Available && TryGetPlatformHandle()?.Handle is { } window)
            WindowsToast.Show(window, who, text, () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                ShowFromTray();
                SelectConversation(conv);
            }));
    }

    // Shows another text channel of a room, as if it had been picked there.
    private void ShowChannel(ConversationVm conv, string channel)
    {
        if (channel == conv.CurrentChannel || RoomFor(conv) is not { } room) return;
        conv.SelectChannel(channel);
        conv.PendingChannel = null;
        RememberChannel(room, channel);
        MarkShownRead(conv);
        UpdateComposer();
    }

    // Goes to the oldest message that names you or answers you and that you have not seen yet, in whichever room it is.
    private void GoToFirstMention_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        (ConversationVm Conv, MessageVm Message)? first = null;
        foreach (var conv in _conversations.Where(c => c.Mentioned))
        {
            var room = RoomFor(conv);
            var unseen = room != null
                ? conv.AllMessages.Where(m => m.Highlight && m.Channel is { } ch && Marks.IsUnread(room.RoomId, ch, m.Time.ToUnixTimeMilliseconds()))
                : conv.Messages.Skip(Math.Max(0, conv.Messages.Count - conv.Unread)).Where(m => m.Highlight);
            foreach (var m in unseen)
                if (first == null || m.Time < first.Value.Message.Time) first = (conv, m);
        }
        if (first is not { } target) { StatusText.Text = "Nothing unread names you or answers you."; return; }

        SelectConversation(target.Conv);
        if (target.Message.Channel is { } channel) ShowChannel(target.Conv, channel);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (target.Conv.Messages.Contains(target.Message)) MessageList.ScrollIntoView(target.Message);
        });
    }
}
