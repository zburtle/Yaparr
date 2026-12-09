using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Desktop;

// Read receipts in direct chats (see ChatNode.ReadReceipts): the setting, which belongs to the account rather than this computer, and "Read" under the newest of your
// messages the other person has read.
public partial class MainWindow
{
    private bool _showingReadReceipts;

    private void SetUpReadReceipts(ChatNode node)
    {
        ShowReadReceiptsSetting(node);
        ReadReceiptsItem.PropertyChanged += (_, e) =>
        {
            if (e.Property != Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty || _showingReadReceipts) return;
            node.SetReadReceipts(ReadReceiptsItem.IsChecked == true);
            RefreshTheyRead(node);
        };
        // Turned on or off on another of your devices.
        node.SettingChanged += (_, _) => UI(() => { ShowReadReceiptsSetting(node); RefreshTheyRead(node); });
    }

    private void ShowReadReceiptsSetting(ChatNode node)
    {
        _showingReadReceipts = true;
        try { ReadReceiptsItem.IsChecked = node.ReadReceipts; }
        finally { _showingReadReceipts = false; }
    }

    private void RefreshTheyRead(ChatNode node)
    {
        List<KeyValuePair<PeerId, ConversationVm>> chats;
        lock (_directConversations) chats = _directConversations.ToList();
        foreach (var (person, conv) in chats) conv.SetTheyRead(node.GetDirectChat(person).TheyReadUpTo);
    }
}
