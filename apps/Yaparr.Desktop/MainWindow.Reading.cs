using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Yaparr.Desktop;

// Reading and writing in more than one chat: each chat (and each text channel of a room) keeps what was typed and not sent, and a list scrolled up to read
// earlier messages stays where it is when new ones come, with a button back to the newest.
public partial class MainWindow
{
    // How far from the newest message (in pixels) the list has to be for the button back to it to show, and how close counts as at the end.
    private const double JumpButtonAfter = 300;
    private const double AtEndWithin = 40;

    private readonly Dictionary<(ConversationVm Chat, string Channel), string> _drafts = new();
    private (ConversationVm Chat, string Channel)? _draftFor;
    private ConversationVm? _draftWatched;
    private int _newBelow;

    // What was in the box before an edit took it over, to give back when the edit ends.
    private string? _draftBeforeEdit;

    private static string DraftChannel(ConversationVm chat) => chat.IsRoom ? chat.CurrentChannel : "";

    /// <summary>
    /// Keeps the box in step with what is on show: when the chat or channel changed, what was typed goes with the one that was on show and the new one's
    /// words come back.
    /// </summary>
    private void SyncDraft()
    {
        (ConversationVm, string)? now = _selected is { } chat ? (chat, DraftChannel(chat)) : null;
        if (now == _draftFor) return;
        if (_draftFor is { } before)
        {
            var text = _editing != null ? _draftBeforeEdit ?? "" : InputBox.Text ?? "";
            if (string.IsNullOrWhiteSpace(text)) _drafts.Remove(before); else _drafts[before] = text;
        }
        _draftFor = now;
        if (_editing != null) { _editing = null; ReplyBar.IsVisible = false; }
        _draftBeforeEdit = null;
        InputBox.Text = now is { } at && _drafts.TryGetValue(at, out var saved) ? saved : "";
        InputBox.CaretIndex = InputBox.Text?.Length ?? 0;
        ShowPastedPicture();

        // A room's channel can change while the room stays open (a click on another channel, a quote, a search result): follow it.
        if (_draftWatched != _selected)
        {
            if (_draftWatched != null) _draftWatched.PropertyChanged -= DraftChat_PropertyChanged;
            _draftWatched = _selected;
            if (_draftWatched != null) _draftWatched.PropertyChanged += DraftChat_PropertyChanged;
        }
    }

    private void DraftChat_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConversationVm.CurrentChannel) || sender != _selected) return;
        SyncDraft();
        ResetJump();
    }

    private void WireReading()
    {
        AddHandler(KeyDownEvent, (object? _, KeyEventArgs e) =>
        {
            if (e.Key == Key.End && e.KeyModifiers == KeyModifiers.Control && _selected != null && JumpToLatestButton.IsVisible)
            {
                e.Handled = true;
                JumpToLatest();
            }
        }, RoutingStrategies.Tunnel);
    }

    // How far the list is from its end, in pixels (0 when there is nothing to scroll).
    private double DistanceFromEnd() =>
        _messageScroll is { } s ? Math.Max(0, s.Extent.Height - s.Offset.Y - s.Viewport.Height) : 0;

    private bool IsAtEnd() => _messageScroll is not { Viewport.Height: > 0 } || DistanceFromEnd() <= AtEndWithin;

    private void UpdateJumpButton()
    {
        double away = DistanceFromEnd();
        if (away <= AtEndWithin) _newBelow = 0;
        JumpToLatestButton.IsVisible = _selected != null && (away > JumpButtonAfter || _newBelow > 0 && away > AtEndWithin);
        JumpToLatestText.Text = _newBelow switch { 0 => "Jump to latest", 1 => "1 new message", var n => $"{n} new messages" };
    }

    /// <summary>A message came into the chat on show: the list follows it when it is at the end (or the message is yours), else the button counts it.</summary>
    private void FollowNewMessage(MessageVm message)
    {
        if (message.IsMine || IsAtEnd()) { ScrollToEnd(); return; }
        _newBelow++;
        UpdateJumpButton();
    }

    private void ResetJump()
    {
        _newBelow = 0;
        JumpToLatestButton.IsVisible = false;
    }

    private void JumpToLatest_Click(object? sender, RoutedEventArgs e) => JumpToLatest();

    private void JumpToLatest()
    {
        ResetJump();
        ScrollToEnd();
        InputBox.Focus();
    }

    /// <summary>On opening a chat with a "New messages" line far up, the line is brought to the top of the list instead of showing only the newest.</summary>
    private void ShowNewLine(ConversationVm chat)
    {
        if (chat.NewLine is not { } line) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_selected == chat && chat.Messages.Contains(line)) MessageList.ScrollIntoView(line);
        }, DispatcherPriority.Background);
    }
}
