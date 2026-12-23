using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Yaparr.Plugins.Avalonia;

namespace Yaparr.AndroidApp;

// Activities made by plugins (a game of chess): started from the + sheet, drawn inside the message, played by tapping a piece and then a square.
public sealed partial class MainView
{
    private void StartChessClicked() => StartGame("chess", "");

    // The bag of a game of Scrabble is shuffled from a seed that goes in the message that starts it.
    private void StartWhiteboardClicked() => StartGame("whiteboard", "");

    private void StartScrabbleClicked() => StartGame("scrabble", Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());

    private async void StartGame(string plugin, string init)
    {
        if (_current is not { } chat || _session == null) return;
        try
        {
            // One to a chat: the one that is going is opened, and a new one is started only when there is none (or it is over).
            if (await _session.StartActivityAsync(chat, plugin, init) is { ActivityPlugin: not null } line && _current == chat) OpenActivity(line);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ShowChatNote(chat, "Could not start the game: " + ex.Message);
        }
        ScrollToEnd();
    }

    private void OpenActivity(Line line)
    {
        if (line.ActivityPlugin is not { } plugin) return;
        ActivityTitle.Text = plugin.Title;
        ActivityPanel.DataContext = line;
        ActivityFullBoard.MaxBoardWidth = Math.Max(240, Bounds.Width - 24);
        ActivityPanel.IsVisible = true;
    }

    // A tap on the small board in a message opens it big, in a sheet over the chat. The sheet shows the same line, so it follows the game as it moves.
    private void ActivityOpenTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not Line { ActivityPlugin: not null } line) return;
        OpenActivity(line);
        e.Handled = true;
    }

    private void ActivityCloseClicked(object? sender, RoutedEventArgs e)
    {
        ActivityPanel.IsVisible = false;
        ActivityPanel.DataContext = null;
    }

    private async Task AddToBoardAsync(ActivityBoard board, string what, Chat chat)
    {
        if (_session == null) return;
        try
        {
            if (what == "!text")
            {
                AskText("The words to put on the whiteboard:", "", words => board.PlaceText(words.Trim()), maxLength: 120, ok: "Place");
                return;
            }
            if (MainActivity.Instance is not { } activity) return;
            var picked = await activity.PickPicturesAsync();
            if (picked.Count == 0) return;
            board.PlacePicture(await _session.PrepareActivityPictureAsync(picked[0].Bytes, picked[0].Name));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ShowChatNote(chat, "Could not use that picture: " + ex.Message);
        }
    }

    // A tap on a cell or a button of a board: the plugin says what it means (a piece chosen, or a move made).
    private async void ActivityCellTapped(object? sender, CellTappedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is not Line line || _session == null || _current is not { } chat) return;
        // Words and pictures need something from the person first (what to write, which picture), so the app asks, and then the board waits for a tap to say where.
        if (e.Cell is "!text" or "!image" && e.Source is ActivityBoard board)
        {
            e.Handled = true;
            await AddToBoardAsync(board, e.Cell, chat);
            return;
        }
        try
        {
            // A rematch: the plugin asks for a new game, which is started here as from the + sheet and opened in place of the finished one.
            if (await _session.TapActivityAsync(line, e.Cell) is { } start && line.ActivityPlugin is { } plugin) StartGame(plugin.Id, start);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ShowChatNote(chat, "That move did not go through: " + ex.Message);
        }
    }
}
