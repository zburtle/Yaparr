using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

/// <summary>One line of the search results.</summary>
public sealed class SearchRowView
{
    public SearchRowView(SearchRow row)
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

// Searching the messages this phone holds (see ISearchableHistory), in every room and chat or in one (in:). A tap goes to the message.
public partial class MainView
{
    private const int SearchPage = 100;
    private readonly ObservableCollection<SearchRowView> _searchRows = new();
    private CancellationTokenSource? _searching;

    private void SearchClicked(object? sender, RoutedEventArgs e)
    {
        SearchList.ItemsSource = _searchRows;
        ShowOnly(SearchPanel);
        SearchBox.Focus();
    }

    private void SearchBackClicked(object? sender, RoutedEventArgs e)
    {
        _searching?.Cancel();
        ShowOnly(ListPanel);
    }

    // The rooms and chats the search can be limited to, by name.
    private List<SearchPlace> SearchPlaces() =>
        _session == null ? new() : _session.Chats.Select(c => c.Room is { } room
            ? SearchPlace.Room(room.RoomId, c.Title, c.EveryChannel.Select(ch => (ch.Id, ch.Name)))
            : c.Direct is { } direct ? SearchPlace.Chat(direct.PeerId.Value, c.Title) : null).OfType<SearchPlace>().ToList();

    // Searches a moment after the last key, off the interface thread (it is a query on the database).
    private async void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        _searching?.Cancel();
        var cancel = _searching = new CancellationTokenSource();
        var places = SearchPlaces();
        var plan = MessageSearchPlan.Plan(SearchBox.Text ?? "", places, SearchPage);
        if (plan.Request == null)
        {
            _searchRows.Clear();
            SearchStatus.Text = plan.Problem ?? "Words, from:name, in:room, after:2026-01-31, before:2026-02-28";
            return;
        }
        if (_session?.MessageSearch is not { } search) { _searchRows.Clear(); SearchStatus.Text = "The history is not open."; return; }
        try
        {
            await Task.Delay(250, cancel.Token);
            var hits = await Task.Run(() => search.Search(plan.Request), cancel.Token);
            if (cancel.IsCancellationRequested) return;
            _searchRows.Clear();
            foreach (var row in MessageSearchPlan.Rows(hits, places, DateTimeOffset.Now)) _searchRows.Add(new SearchRowView(row));
            SearchStatus.Text = hits.Count == 0 ? "Nothing found on this phone."
                : hits.Count >= SearchPage ? $"The newest {SearchPage}: add words, a name (from:) or dates to narrow it."
                : hits.Count == 1 ? "1 message" : $"{hits.Count} messages";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException)
        {
            SearchStatus.Text = "The search could not be made.";
            System.Diagnostics.Debug.WriteLine("The search failed: " + ex.Message);
        }
    }

    // A tap goes to the message: its chat, its text channel, and the message itself scrolled into view.
    private async void SearchSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (SearchList.SelectedItem is not SearchRowView row) return;
        SearchList.SelectedItem = null;
        if (_session is not { } session) return;
        var hit = row.Hit;
        if (session.FindChat(hit.IsDirect ? hit.Peer! : hit.Scope) is not { } chat || chat.IsRoom == hit.IsDirect) { SearchStatus.Text = "That room or chat is not in your list any more."; return; }
        OpenChat(chat);
        var channel = hit.Channel ?? RoomChannels.DefaultText;
        if (chat.IsRoom && channel != chat.CurrentChannel && chat.EveryChannel.Any(c => c.Id == channel)) session.SelectChannel(chat, channel);
        // This phone holds the message, so it is shown at once; one older than what is on screen is brought in like a reply's original. A chat names a message on screen
        // by who sent it, not by the key the history keeps it under, so the chat is asked for that one.
        var key = hit.IsDirect ? chat.Direct?.ShowHeld(hit.Key) : hit.Key;
        if (key == null) { chat.Status = "That message is no longer here"; return; }
        await GoToMessageAsync(chat, key);
    }
}
