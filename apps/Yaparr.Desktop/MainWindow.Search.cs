using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>One line of the search results.</summary>
public sealed class SearchItem
{
    public SearchItem(SearchRow row)
    {
        Hit = row.Hit;
        Heading = row.Sender.Length > 0 ? $"{row.Where} · {row.Sender}" : row.Where;
        Snippet = row.Snippet;
        Parts = row.Parts;
        TimeText = row.TimeText;
    }

    public SearchHit Hit { get; }
    public string Heading { get; }
    public string Snippet { get; }
    public IReadOnlyList<SnippetPart> Parts { get; }
    public string TimeText { get; }
}

// Searching the messages this device holds (see ISearchableHistory): over the window, with the rooms and chats it knows by name so that in: can name one.
public partial class MainWindow
{
    private const int SearchPage = 100;
    private readonly ObservableCollection<SearchItem> _searchItems = new();
    private CancellationTokenSource? _searching;
    private object? _searchOpener;

    private void Search_Click(object? sender, RoutedEventArgs e) => ShowSearch();

    private void ShowSearch()
    {
        if (SearchOverlay.IsVisible) return;
        _searchOpener = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        SearchList.ItemsSource = _searchItems;
        SearchOverlay.IsVisible = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { SearchBox.Focus(); SearchBox.SelectAll(); });
    }

    private void CloseSearch()
    {
        if (!SearchOverlay.IsVisible) return;
        _searching?.Cancel();
        SearchOverlay.IsVisible = false;
        (_searchOpener as Control)?.Focus();
        _searchOpener = null;
    }

    private void CloseSearch_Click(object? sender, RoutedEventArgs e) => CloseSearch();

    private void SearchOverlay_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == SearchOverlay) CloseSearch();
    }

    private void SearchOverlay_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseSearch();
        e.Handled = true;
    }

    // The rooms and chats the search can be limited to, by name.
    private List<SearchPlace> SearchPlaces()
    {
        var places = new List<SearchPlace>();
        foreach (var conv in _conversations)
        {
            if (conv.IsRoom && RoomFor(conv) is { } room)
                places.Add(SearchPlace.Room(room.RoomId, conv.Title, conv.TextChannels.Select(c => (c.Id, c.Name))));
            else if (!conv.IsRoom && conv.PeerId is { } peer)
                places.Add(SearchPlace.Chat(peer, conv.Title));
        }
        return places;
    }

    // Searches a moment after the last key, off the interface thread (it is a query on the database).
    private async void SearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        _searching?.Cancel();
        var cancel = _searching = new CancellationTokenSource();
        var input = SearchBox.Text ?? "";
        var places = SearchPlaces();
        var plan = MessageSearchPlan.Plan(input, places, SearchPage);
        if (plan.Request == null)
        {
            _searchItems.Clear();
            SearchStatus.Text = plan.Problem ?? "Searches the messages this device holds.";
            return;
        }
        if (_historyStore is not { } store) { _searchItems.Clear(); SearchStatus.Text = "The history is not open."; return; }
        try
        {
            await Task.Delay(250, cancel.Token);
            var hits = await Task.Run(() => store.Search(plan.Request), cancel.Token);
            if (cancel.IsCancellationRequested) return;
            _searchItems.Clear();
            foreach (var row in MessageSearchPlan.Rows(hits, places, DateTimeOffset.Now)) _searchItems.Add(new SearchItem(row));
            SearchStatus.Text = hits.Count == 0 ? "Nothing found on this device."
                : hits.Count >= SearchPage ? $"The newest {SearchPage}: add words, a name (from:) or dates to narrow it."
                : hits.Count == 1 ? "1 message" : $"{hits.Count} messages";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException)
        {
            _log.Write("The search failed: " + ex.Message);
            SearchStatus.Text = "The search could not be made.";
        }
    }

    // A click goes to the message: its chat, its text channel, and the message itself scrolled into view.
    private async void SearchList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SearchList.SelectedItem is not SearchItem item) return;
        SearchList.SelectedItem = null;
        var hit = item.Hit;
        var conv = _conversations.FirstOrDefault(c => c.IsRoom ? RoomFor(c)?.RoomId == hit.Scope : c.PeerId != null && DirectRemovals.Prefix + c.PeerId == hit.Scope);
        if (conv == null) { SearchStatus.Text = "That room or chat is not in your list any more."; return; }
        CloseSearch();
        ShowFromTray();
        SelectConversation(conv);
        var channel = hit.Channel ?? RoomChannels.DefaultText;
        if (conv.IsRoom && conv.TextChannels.Any(c => c.Id == channel)) ShowChannel(conv, channel);
        // This device holds the message, so it is shown at once; one older than what is on screen is brought in like a reply's original. A chat names a message on screen
        // by who sent it, not by the key the history keeps it under, so the chat is asked for that one.
        var key = hit.IsDirect ? DirectChatFor(conv)?.ShowHeld(hit.Key) : hit.Key;
        if (key == null) { StatusText.Text = "That message is no longer here."; return; }
        await GoToMessageAsync(conv, key);
    }
}
