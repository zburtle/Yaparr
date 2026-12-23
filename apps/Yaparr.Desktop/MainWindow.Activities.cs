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
    private void Whiteboard_Click(object? sender, RoutedEventArgs e) => StartGame("whiteboard", "");

    private void Scrabble_Click(object? sender, RoutedEventArgs e) =>
        StartGame("scrabble", Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());

    private async void StartGame(string plugin, string init)
    {
        PlusPopup.IsOpen = false;
        var conv = _selected;
        if (conv == null || _node == null) return;
        // A game is for two, in a direct chat; a shared activity (a whiteboard) is for everyone, in a room as well.
        var shared = _node.Plugins.Find(plugin)?.Shared == true;
        var room = shared && conv.IsRoom ? _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key : null;
        var direct = room == null && !conv.IsRoom && !conv.IsNotes ? DirectChatFor(conv) : null;
        if (room == null && direct == null)
        {
            StatusText.Text = shared ? "A whiteboard is for a room or a chat with someone." : "A game is played in a direct chat with someone.";
            return;
        }
        try
        {
            // One to a chat: the one that is going is gone to, and a new one is started only when there is none (or it is over).
            var (key, isNew) = room != null
                ? await room.OpenActivityAsync(plugin, init, conv.CurrentChannel == RoomChannels.DefaultText ? null : conv.CurrentChannel)
                : await direct!.OpenActivityAsync(plugin, init);
            if (!isNew)
            {
                if (_selected == conv) await GoToMessageAsync(conv, key);
                return;
            }
            var message = room != null ? room.GetMessage(key) : direct!.GetMessage(key);
            if (_selected != conv || message == null) return;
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
        if (vm.ActivityPlugin?.Shared != true) vm.ActivitySelection.Clear();   // what you chose in a game is dropped when it moves; a pen colour is kept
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

    private async Task AddToBoardAsync(ActivityBoard board, string what)
    {
        if (_node == null) return;
        try
        {
            if (what == "!text")
            {
                var words = (await PromptDialog.AskAsync(this, "The words to put on the whiteboard:", ""))?.Trim();
                if (!string.IsNullOrEmpty(words)) board.PlaceText(words.Length > 120 ? words[..120] : words);
                return;
            }
            var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "Choose a picture to put on the whiteboard",
                AllowMultiple = false,
                FileTypeFilter = new[] { new Avalonia.Platform.Storage.FilePickerFileType("Pictures") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp" } } },
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            var original = await ReadLimitedAsync(stream, 40 * 1024 * 1024);
            if (original == null) { StatusText.Text = "That picture is too big."; return; }
            var prepared = await Task.Run(() => ImageTools.Prepare(original, files[0].Name));
            board.PlacePicture(_node.PrepareAttachment(prepared.Bytes, prepared.FileName, prepared.Thumbnail));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            StatusText.Text = "Could not use that: " + ex.Message;
        }
    }

    // The files of the pictures on whiteboards: where to read one, how to fetch one this device does not have (from the people of the chat on show), and when one has come.
    private void WireActivityPictures(ChatNode node)
    {
        ActivityPictures.Reader = hash => node.ReadAttachment(hash);
        ActivityPictures.Fetcher = (hash, size, force) =>
        {
            var conv = _selected;
            if (conv == null) return Task.FromResult(AttachmentState.Unavailable);
            if (conv.IsRoom) return _roomConversations.FirstOrDefault(kv => kv.Value == conv).Key is { } room ? node.FetchActivityPictureAsync(hash, size, room, null, force) : Task.FromResult(AttachmentState.Unavailable);
            return DirectChatFor(conv) is { } direct ? node.FetchActivityPictureAsync(hash, size, null, direct.PeerId, force) : Task.FromResult(AttachmentState.Unavailable);
        };
        node.AttachmentChanged += update => { if (update.State == AttachmentState.Ready) ActivityPictures.NotifyArrived(update.Hash); };
    }

    // A tap: the plugin says what it means (a cell chosen, or a move to make).
    private async void ActivityCell_Tapped(object? sender, CellTappedEventArgs e)
    {
        if ((e.Source as Avalonia.Controls.Control)?.DataContext is not MessageVm vm || _node == null || vm.Key == null) return;
        if (vm.ActivityHost is not { } host || vm.ActivityPlugin is not { } plugin || host.GetActivity(vm.Key) is not { } game) return;
        // Words and pictures need something from the person first (what to write, which picture), so the app asks, and then the board waits for a tap to say where.
        if (e.Cell is "!text" or "!image" && e.Source is ActivityBoard board)
        {
            e.Handled = true;
            await AddToBoardAsync(board, e.Cell);
            return;
        }
        try
        {
            var tapped = plugin.Tap(game.State, vm.ActivitySelection, e.Cell, _node.AccountId.Value);
            vm.ActivitySelection.Clear();
            vm.ActivitySelection.AddRange(tapped.Selection);
            DrawActivity(vm);
            if (tapped.Move != null) await host.MoveAsync(vm.Key, tapped.Move);
            if (tapped.Start != null) StartGame(plugin.Id, tapped.Start);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            StatusText.Text = "That move did not go through: " + ex.Message;
            vm.ActivitySelection.Clear();
            DrawActivity(vm);
        }
    }
}
