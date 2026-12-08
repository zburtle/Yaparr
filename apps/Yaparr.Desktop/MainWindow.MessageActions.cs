using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Yaparr.Desktop;

// What can be done to a message: one menu, the same from a right click anywhere on it (its words included) and from the More button that shows
// on the message under the pointer. The words have no menu of their own, which used to hide this one behind a lone "Copy".
public partial class MainWindow
{
    // The words that were right-clicked, for "Copy" of what is selected in them.
    private MessageText? _menuText;

    private void SetUpMessageActions()
    {
        MessageList.AddHandler(PointerPressedEvent, (object? _, PointerPressedEventArgs e) =>
        {
            if (e.GetCurrentPoint(MessageList).Properties.IsRightButtonPressed) _menuText = (e.Source as Visual)?.FindAncestorOfType<MessageText>(includeSelf: true);
        }, RoutingStrategies.Tunnel);
        // Opened from More it sits under the button; a right click after that opens it at the pointer again.
        if (MessageList.ContextMenu is { } menu) menu.Closed += (_, _) => { menu.PlacementTarget = null; menu.Placement = PlacementMode.Pointer; };
    }

    // "Copy" for words selected in the message, "Copy text" for all of them.
    private void ShowCopyItems(MessageVm? message)
    {
        var selected = _menuText?.DataContext == message ? _menuText?.SelectedText : null;
        CopySelectionItem.IsVisible = !string.IsNullOrEmpty(selected);
        CopyTextItem.IsVisible = message is { IsSystem: false, HasPlainText: true } && !string.IsNullOrEmpty(message.Text);
        ForwardItem.IsVisible = message != null && CanForward(message);
    }

    private async void CopySelection_Click(object? sender, RoutedEventArgs e)
    {
        if (_menuText?.SelectedText is { Length: > 0 } text) await CopyToClipboardAsync(text);
    }

    private async void CopyText_Click(object? sender, RoutedEventArgs e)
    {
        if (MessageList.SelectedItem is MessageVm { Text: { Length: > 0 } text }) await CopyToClipboardAsync(text);
    }

    private async Task CopyToClipboardAsync(string text)
    {
        if (!await Dialogs.CopyAsync(this, text)) StatusText.Text = "Couldn't copy: another program is using the clipboard. Try again.";
    }

    // "Show more" under a long message opens it out; "Show less" folds it again.
    private void ShowMore_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.DataContext is MessageVm message) message.Expanded = !message.Expanded;
    }

    // The More button on a message: picks that message and opens its menu under the button.
    private void MessageMoreHover_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Control button || button.FindAncestorOfType<ListBoxItem>() is not { } item) return;
        _menuText = null;
        item.IsSelected = true;
        if (MessageList.ContextMenu is { } menu)
        {
            // Opened from code the menu does not ask which items apply, so this does, as a right click would.
            var asking = new System.ComponentModel.CancelEventArgs();
            MessageMenu_Opening(menu, asking);
            if (asking.Cancel) return;
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.BottomEdgeAlignedRight;
            menu.Open(MessageList);   // opened on the list it belongs to, shown under the button
        }
    }

    // Up in an empty message box: change the last message of yours that can be changed, if it is among the latest few.
    private bool EditLastMessage()
    {
        if (_selected is not { } conv) return false;
        var mine = conv.Messages.Reverse().Take(50).FirstOrDefault(m => m.IsMine && !m.IsSystem);
        if (mine == null || !CanEdit(mine)) return false;
        MessageList.SelectedItem = mine;
        MessageList.ScrollIntoView(mine);
        StartEdit(mine);
        return true;
    }
}
