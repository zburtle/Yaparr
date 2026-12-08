using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Yaparr.AndroidApp;

// Reading and writing in more than one chat, as on the computer: each chat (and each text channel of a room) keeps what was typed and not sent, a list
// scrolled up to read earlier messages stays where it is when new ones come, with a button back to the newest, and a chat opens at the "New messages" line.
public partial class MainView
{
    // How far from the newest message (in pixels) the list has to be for the button back to it to show, and how close counts as at the end.
    private const double JumpButtonAfter = 400;
    private const double AtEndWithin = 48;

    private readonly Dictionary<(Chat Chat, string Channel), string> _drafts = new();
    private (Chat Chat, string Channel)? _draftFor;
    private Chat? _draftWatched;
    private int _newBelow;

    // What was in the box before an edit took it over, to give back when the edit ends.
    private string? _draftBeforeEdit;

    private static string DraftChannel(Chat chat) => chat.IsRoom ? chat.CurrentChannel : "";

    /// <summary>
    /// Keeps the box in step with what is on show: when the chat or channel changed, what was typed goes with the one that was on show and the new one's
    /// words come back.
    /// </summary>
    private void SyncDraft()
    {
        (Chat, string)? now = _current is { } chat ? (chat, DraftChannel(chat)) : null;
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

        // A room's channel can change while the room stays open (a tap on another channel, a quote, a search result): follow it.
        if (_draftWatched != _current)
        {
            if (_draftWatched != null) _draftWatched.PropertyChanged -= DraftChatChanged;
            _draftWatched = _current;
            if (_draftWatched != null) _draftWatched.PropertyChanged += DraftChatChanged;
        }
    }

    private void DraftChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Chat.CurrentChannel) || sender != _current) return;
        SyncDraft();
        ResetJump();
    }

    // How far the list is from its end, in pixels (0 when there is nothing to scroll).
    private double DistanceFromEnd() =>
        _messagesScroll is { } s ? Math.Max(0, s.Extent.Height - s.Offset.Y - s.Viewport.Height) : 0;

    private bool IsAtEnd() => _messagesScroll is not { Viewport.Height: > 0 } || DistanceFromEnd() <= AtEndWithin;

    private void UpdateJumpButton()
    {
        double away = DistanceFromEnd();
        if (away <= AtEndWithin) _newBelow = 0;
        JumpPanel.IsVisible = _current != null && (away > JumpButtonAfter || _newBelow > 0 && away > AtEndWithin);
        JumpText.Text = _newBelow switch { 0 => "Jump to latest", 1 => "1 new message", var n => $"{n} new messages" };
    }

    /// <summary>The messages on show changed: a new one at the end is followed when the list is at the end (or it is yours), else the button counts it.</summary>
    private void ShownChanged(Chat chat, NotifyCollectionChangedEventArgs e)
    {
        if (_current != chat || chat.AddingEarlier) return;
        if (chat.Rebuilding || e.Action == NotifyCollectionChangedAction.Reset) { ScrollToEnd(); return; }
        // Only a message put at the end is new (one from the history can go in further up).
        bool last = e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex + (e.NewItems?.Count ?? 1) >= chat.Shown.Count;
        if (IsAtEnd() || last && e.NewItems?[0] is Line { Mine: true }) { ScrollToEnd(); return; }
        if (!last) return;
        _newBelow += e.NewItems?.Count ?? 1;
        UpdateJumpButton();
    }

    private void ResetJump()
    {
        _newBelow = 0;
        JumpPanel.IsVisible = false;
    }

    private void JumpClicked(object? sender, RoutedEventArgs e)
    {
        ResetJump();
        ScrollToEnd();
    }

    /// <summary>On opening a chat with a "New messages" line far up, the line is brought to the top of the list instead of showing only the newest.</summary>
    private void ShowNewLine(Chat chat)
    {
        if (chat.NewLine is not { } line) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_current == chat && chat.Shown.Contains(line)) Messages.ScrollIntoView(line);
        }, DispatcherPriority.Background);
    }

    // "Show more" under a long message opens it out; "Show less" folds it again.
    private void ShowMoreTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: Line line }) return;
        e.Handled = true;
        line.Expanded = !line.Expanded;
    }
}
