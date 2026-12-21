using Avalonia.Controls;
using Yaparr.Plugins.Avalonia;

namespace Yaparr.AndroidApp;

// Activities made by plugins (a game of chess): started from the + sheet, drawn inside the message, played by tapping a piece and then a square.
public sealed partial class MainView
{
    private async void StartChessClicked()
    {
        if (_current is not { } chat || _session == null) return;
        try { await _session.StartActivityAsync(chat, "chess"); }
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
