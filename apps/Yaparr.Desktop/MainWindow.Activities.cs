using Avalonia.Interactivity;
using Yaparr.Chat;
using Yaparr.Plugins.Avalonia;

namespace Yaparr.Desktop;

// Activities made by plugins (a game of chess): started from the + button's picker, drawn inside the message from what the plugin says, played by tapping.
public partial class MainWindow
{
    private void WireActivities() => AddHandler(ActivityBoard.CellTappedEvent, ActivityCell_Tapped);

    private void Chess_Click(object? sender, RoutedEventArgs e) => StartGame("chess", "");

    // The bag of a game of Scrabble is shuffled from a seed that goes in the message that starts it.
    private void Scrabble_Click(object? sender, RoutedEventArgs e) =>
        StartGame("scrabble", Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());

    private async void StartGame(string plugin, string init)
    {
        PlusPopup.IsOpen = false;
        var conv = _selected;
        if (conv == null || _node == null) return;
        var direct = conv.IsRoom || conv.IsNotes ? null : DirectChatFor(conv);
        if (direct == null)
        {
            StatusText.Text = "A game is played in a direct chat with someone.";
            return;
        }
        try
        {
            var key = await direct.StartActivityAsync(plugin, init);
            if (_selected != conv || direct.GetMessage(key) is not { } message) return;
            var vm = ToVm(message);
            conv.Add(vm);
            vm.SetReactions(Array.Empty<ReactionSummary>(), _node.AccountId, account => AccountName(conv, account, _node.AccountId));
            ScrollToEnd();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            StatusText.Text = "Couldn't start the game: " + ex.Message;
        }
    }

    // A message that starts an activity: when this device has the plugin it is drawn as the activity, otherwise the words of the message stay.
    private void SetUpActivity(MessageVm vm, ChatMessage m)
    {
        if (_node == null || vm.Activity is not { } activity || _node.Plugins.Find(activity.Plugin) is not { } plugin) return;
        IActivityHost? host = m.Room != null
            ? _roomConversations.Keys.FirstOrDefault(r => r.Name == m.Room)
            : _directConversations.Keys.Select(p => _node.GetDirectChat(p)).FirstOrDefault(d => d.GetActivity(m.Key) != null);
        if (host == null) return;
        vm.ActivityHost = host;
        vm.ActivityPlugin = plugin;
        DrawActivity(vm);
    }

    private void RefreshActivity(ConversationVm conv, string key)
    {
        if (conv.FindByKey(key) is not { } vm || vm.ActivityHost == null) return;
        vm.ActivitySelection.Clear();
        DrawActivity(vm);
    }

    // Asks the plugin what to draw for this person from where the game has got to.
    private void DrawActivity(MessageVm vm)
    {
        if (_node == null || vm.Key == null || vm.ActivityHost is not { } host || vm.ActivityPlugin is not { } plugin) return;
        try
        {
            vm.ActivityView = host.GetActivity(vm.Key) is { } game ? WithRecord(plugin.View(game.State, vm.ActivitySelection, _node.AccountId.Value), host, plugin) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Write("the " + plugin.Id + " plugin could not draw: " + ex.Message);
            vm.ActivityView = null;
        }
    }

    // Under the board: how you stand against this opponent so far (a direct chat only).
    private static ActivityView WithRecord(ActivityView view, IActivityHost host, IActivityPlugin plugin) =>
        host is DirectChat direct && direct.GetRecord(plugin.Id) is { Total: > 0 } record ? view with { Footer = record.Describe(direct.DisplayName) } : view;

    // A tap: the plugin says what it means (a cell chosen, or a move to make).
    private async void ActivityCell_Tapped(object? sender, CellTappedEventArgs e)
    {
        if ((e.Source as Avalonia.Controls.Control)?.DataContext is not MessageVm vm || _node == null || vm.Key == null) return;
        if (vm.ActivityHost is not { } host || vm.ActivityPlugin is not { } plugin || host.GetActivity(vm.Key) is not { } game) return;
        try
        {
            var tapped = plugin.Tap(game.State, vm.ActivitySelection, e.Cell, _node.AccountId.Value);
            vm.ActivitySelection.Clear();
            vm.ActivitySelection.AddRange(tapped.Selection);
            DrawActivity(vm);
            if (tapped.Move != null) await host.MoveAsync(vm.Key, tapped.Move);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            StatusText.Text = "That move did not go through: " + ex.Message;
            vm.ActivitySelection.Clear();
            DrawActivity(vm);
        }
    }
}
