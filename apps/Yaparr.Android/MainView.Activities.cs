using Avalonia.Controls;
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
        try { await _session.StartActivityAsync(chat, plugin, init); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ShowChatNote(chat, "Could not start the game: " + ex.Message);
        }
        ScrollToEnd();
    }

    // A tap on a cell or a button of a board: the plugin says what it means (a piece chosen, or a move made).
    private async void ActivityCellTapped(object? sender, CellTappedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is not Line line || _session == null || _current is not { } chat) return;
        try { await _session.TapActivityAsync(line, e.Cell); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ShowChatNote(chat, "That move did not go through: " + ex.Message);
        }
    }
}
