using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

/// <summary>A person offered in the list that opens when you type @.</summary>
public sealed record MentionChoice(PeerId Account, string Name, bool Online)
{
    public string Label => Online ? Name : Name + "  (away)";
}

// Answering a message, and naming people with @.
public partial class MainWindow
{
    private MessageVm? _replyTo;
    private readonly List<Mention> _chosenMentions = new();
    private int _mentionStart = -1, _mentionDone = -1;
    private string _mentionDoneTag = "";

    private void SetUpReplies()
    {
        InputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty || e.Property == TextBox.CaretIndexProperty) UpdateMentionList();
        };
        // Clicking the list takes the focus from the box for a moment; that must not close it before the click counts.
        InputBox.LostFocus += (_, _) => { if (!MentionList.IsPointerOver) CloseMentionList(); };
        MentionList.PointerReleased += (_, _) => { if (MentionList.SelectedItem != null) AcceptMention(); };
    }

    // ---- replying

    private void Reply_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is MessageVm { Key: not null, IsSystem: false } message) StartReply(message);
    }

    private void ReplyHover_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.DataContext is MessageVm { Key: not null, IsSystem: false } message) StartReply(message);
    }

    private void StartReply(MessageVm message)
    {
        if (_editing != null) ClearReply();
        _replyTo = message;
        ReplyBarTitle.Text = message.IsMine ? "Replying to yourself" : "Replying to " + message.Sender;
        ReplyBarText.Text = message.Preview;
        ReplyBar.IsVisible = true;
        InputBox.Focus();
    }

    // ---- editing: the composer holds the words of your own message until you send them or press Escape

    private MessageVm? _editing;

    private void EditMessage_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is MessageVm message && CanEdit(message)) StartEdit(message);
    }

    // Only the words of your own plain message in a room or a chat with someone can be changed (not a note).
    private bool CanEdit(MessageVm message) =>
        (SelectedRoom != null || _selected is { IsRoom: false, IsNotes: false })
        && message is { Key: not null, IsSystem: false, IsMine: true, Attachment: null, File: null, Poll: null, Invite: null };

    private void StartEdit(MessageVm message)
    {
        ClearReply();
        _draftBeforeEdit = InputBox.Text;
        _editing = message;
        ReplyBarTitle.Text = "Editing your message (everyone who is online sees the new words; anyone who saw the old ones may keep them)";
        ReplyBarText.Text = message.Preview;
        ReplyBar.IsVisible = true;
        InputBox.Text = message.Text;
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
    }

    private void CancelReply_Click(object? sender, RoutedEventArgs e) { ClearReply(); InputBox.Focus(); }

    private void ClearReply()
    {
        // Giving up an edit (or sending it) gives up the words that were put in the box for it, and gives back what was typed before.
        if (_editing != null) { _editing = null; InputBox.Text = _draftBeforeEdit ?? ""; _draftBeforeEdit = null; }
        _replyTo = null;
        ReplyBar.IsVisible = false;
    }

    // Another conversation starts with a clean composer.
    private void ResetComposerExtras()
    {
        ClearReply();
        _chosenMentions.Clear();
        _mentionDone = -1;
        CloseMentionList();
    }

    private Yaparr.Chat.DirectChat? DirectChatFor(ConversationVm conv)
    {
        if (conv.IsRoom || _node is not { } node) return null;
        var direct = _directConversations.FirstOrDefault(kv => kv.Value == conv);
        return direct.Value == conv ? node.GetDirectChat(direct.Key) : null;
    }

    // A click on the quote in a reply goes to the message it answers: in another channel if need be, and when this computer no
    // longer has it, after asking the members who are connected for it.
    private async void Quote_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not MessageVm { ReplyKey: { } key } || _selected is not { } conv) return;
        await GoToMessageAsync(conv, key);
    }

    // Shows the message with this key in its conversation (which must be the one on show): in its channel, scrolled into view.
    private async Task GoToMessageAsync(ConversationVm conv, string key)
    {
        var original = conv.FindByKey(key);
        // A room asks its members; a direct chat asks your other devices and the person's.
        Func<IEnumerable<string>, int>? ask = RoomFor(conv) is { } asking ? asking.RequestMessages : DirectChatFor(conv) is { } direct ? direct.RequestMessages : null;
        if (original == null && ask != null)
        {
            if (ask(new[] { key }) == 0) { StatusText.Text = "Nobody is connected who could have that message."; return; }
            original = conv.FindByKey(key);
            StatusText.Text = "Looking for that message…";
            for (int waited = 0; original == null && waited < 6000; waited += 200)
            {
                await Task.Delay(200);
                original = conv.FindByKey(key);
            }
            StatusText.Text = original == null ? "That message is no longer held by anyone connected." : "";
        }
        if (original == null || _selected != conv) return;
        // The answered message may be in another text channel of the room: go there first.
        if (original.Channel is { } channel && channel != conv.CurrentChannel && RoomFor(conv) is { } room)
        {
            conv.SelectChannel(channel);
            conv.PendingChannel = null;
            RememberChannel(room, channel);
            MarkShownRead(conv);
            UpdateComposer();
        }
        // After the list has been laid out, which a conversation only just opened has not been yet.
        var target = original;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_selected == conv && conv.Messages.Contains(target)) MessageList.ScrollIntoView(target); }, Avalonia.Threading.DispatcherPriority.Background);
        // A message that has only just been put into the list (one older than what was read) has no size yet, so the first scroll lands short of it: again once it has been laid out.
        await Task.Delay(150);
        if (_selected == conv && conv.Messages.Contains(target)) MessageList.ScrollIntoView(target);
    }

    // ---- naming people

    // The people offered while the words before the caret are an @ that starts a word, and what follows it so far.
    private void UpdateMentionList()
    {
        var text = InputBox.Text ?? "";
        int caret = Math.Clamp(InputBox.CaretIndex, 0, text.Length);
        int at = caret == 0 ? -1 : text.LastIndexOf('@', caret - 1);
        // The @ that was just completed (a name picked from the list) stays closed while that name is there. Once it is gone (the message was sent, or the name was
        // deleted) the next @ at the same place opens the list again; this used to stay shut for good after the first pick at the start of a message.
        bool completed = _mentionDone >= 0 && at == _mentionDone && text.AsSpan(at).StartsWith(_mentionDoneTag, StringComparison.OrdinalIgnoreCase);
        if (!completed) _mentionDone = -1;
        if (SelectedRoom is not { } room || _node == null || at < 0 || (at > 0 && !char.IsWhiteSpace(text[at - 1])) || completed) { CloseMentionList(); return; }
        var query = text[(at + 1)..caret];
        if (query.Length > 40 || query.Contains('\n')) { CloseMentionList(); return; }

        var me = _node.AccountId;
        var blocked = _settings.BlockedPeers.Select(b => b.Id).ToHashSet();
        var everyone = room.MyRole >= RoomRole.Admin && Mention.EveryoneName.StartsWith(query, StringComparison.OrdinalIgnoreCase)
            ? new[] { new MentionChoice(Mention.Everyone.Account, Mention.EveryoneName, true) } : Array.Empty<MentionChoice>();
        var choices = everyone.Concat(room.People
            .Where(p => p.Account != me && !blocked.Contains(p.Account.Value) && !room.IsBanned(p.Account) && p.Name.Length > 0)
            .Where(p => query.Length == 0 || p.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Online)
            .ThenByDescending(p => p.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(8)
            .Select(p => new MentionChoice(p.Account, p.Name, p.Online)))
            .ToList();
        if (choices.Count == 0) { CloseMentionList(); return; }

        _mentionStart = at;
        MentionList.ItemsSource = choices;
        MentionList.SelectedIndex = 0;
        MentionPopup.IsOpen = true;
    }

    private void CloseMentionList()
    {
        MentionPopup.IsOpen = false;
        _mentionStart = -1;
    }

    private void AcceptMention()
    {
        if (MentionList.SelectedItem is not MentionChoice choice || _mentionStart < 0) return;
        var text = InputBox.Text ?? "";
        int caret = Math.Clamp(InputBox.CaretIndex, _mentionStart, text.Length);
        var tag = "@" + choice.Name;
        _mentionDone = _mentionStart;
        _mentionDoneTag = tag;
        InputBox.Text = text[.._mentionStart] + tag + " " + text[caret..];
        InputBox.CaretIndex = _mentionStart + tag.Length + 1;
        _chosenMentions.RemoveAll(m => m.Account == choice.Account);
        _chosenMentions.Add(new Mention(choice.Account, choice.Name));
        CloseMentionList();
        InputBox.Focus();
    }

    private void MentionList_DoubleTapped(object? sender, TappedEventArgs e) => AcceptMention();

    // The keys of the list while it is open, and Esc to give up a reply. True when the key was used.
    private bool HandleComposerKey(KeyEventArgs e)
    {
        if (HandleEmojiKey(e)) return true;
        if (MentionPopup.IsOpen)
        {
            int count = (MentionList.ItemsSource as IReadOnlyList<MentionChoice>)?.Count ?? 0;
            switch (e.Key)
            {
                case Key.Down when count > 0: MentionList.SelectedIndex = (MentionList.SelectedIndex + 1) % count; return true;
                case Key.Up when count > 0: MentionList.SelectedIndex = (MentionList.SelectedIndex - 1 + count) % count; return true;
                case Key.Enter or Key.Tab: AcceptMention(); return true;
                case Key.Escape: CloseMentionList(); return true;
            }
            return false;
        }
        if (e.Key == Key.Escape && (_replyTo != null || _editing != null)) { ClearReply(); return true; }
        if (e.Key == Key.Escape && DropPastedPicture()) return true;
        return false;
    }

    // The people named in the words that are being sent: those picked from the list whose @name is still there.
    private List<Mention> ActiveMentions(string text) =>
        _chosenMentions.Where(m => text.Contains(m.Tag, StringComparison.OrdinalIgnoreCase)).ToList();
}
