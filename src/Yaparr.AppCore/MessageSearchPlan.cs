using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>A room or chat as the search box knows it: where its messages are kept (<see cref="Scope"/>), what it is called, and the names of its text channels.</summary>
/// <param name="Scope">A room's id, or <c>d:</c> and the other person's account for a chat (what <see cref="SearchHit.Scope"/> says).</param>
public sealed record SearchPlace(string Scope, string Name, IReadOnlyList<(string Id, string Name)> Channels)
{
    public static SearchPlace Room(string roomId, string name, IEnumerable<(string Id, string Name)> textChannels) => new(roomId, name, textChannels.ToList());

    public static SearchPlace Chat(string peer, string name) => new(DirectRemovals.Prefix + peer, name, Array.Empty<(string, string)>());
}

/// <summary>What typing in the search box comes to: a request to run, a problem to tell the person (an <c>in:</c> that names nothing), or nothing yet (an empty box).</summary>
public sealed record SearchPlan(SearchRequest? Request, string? Problem);

/// <summary>A run of the snippet: what matched is a run of its own, to be drawn stressed.</summary>
public sealed record SnippetPart(string Text, bool Match);

/// <summary>One line of the results: where it was said, who said it, when, and the words around the match (without the marks of <see cref="SearchHit"/>), also as <see cref="Parts"/> with what matched told apart.</summary>
public sealed record SearchRow(SearchHit Hit, string Where, string Sender, string TimeText, string Snippet, IReadOnlyList<SnippetPart> Parts);

/// <summary>What both apps do for the search box: turn the text into a request (knowing the rooms and chats by name), and the hits into lines to show.</summary>
public static class MessageSearchPlan
{
    /// <summary>
    /// <c>in:</c> names a room or chat (the whole name, else its start, else a part of it, ignoring case) or, when none is called that, one text channel of a room (the same
    /// way). Quotes keep spaces in a name (<c>in:"Book club"</c>). A name that fits more than one at the best fit is a problem, not a guess.
    /// </summary>
    public static SearchPlan Plan(string input, IReadOnlyList<SearchPlace> places, int limit = 50, int skip = 0)
    {
        var query = SearchQuery.Parse(input);
        if (query.IsEmpty) return new SearchPlan(null, null);
        string? scope = null, channel = null;
        if (query.In is { } name)
        {
            var found = Resolve(name, places);
            if (found.Problem != null) return new SearchPlan(null, found.Problem);
            (scope, channel) = (found.Scope, found.Channel);
        }
        return new SearchPlan(new SearchRequest(query with { In = null }, scope, channel, limit, skip), null);
    }

    private static (string? Scope, string? Channel, string? Problem) Resolve(string name, IReadOnlyList<SearchPlace> places)
    {
        foreach (var fit in new Func<string, string, bool>[] { (a, b) => a.Equals(b, StringComparison.OrdinalIgnoreCase), (a, b) => a.StartsWith(b, StringComparison.OrdinalIgnoreCase), (a, b) => a.Contains(b, StringComparison.OrdinalIgnoreCase) })
        {
            var rooms = places.Where(p => fit(p.Name, name)).ToList();
            if (rooms.Count == 1) return (rooms[0].Scope, null, null);
            if (rooms.Count > 1) return (null, null, $"More than one room or chat is called like \"{name}\"; type more of its name.");
        }
        foreach (var fit in new Func<string, string, bool>[] { (a, b) => a.Equals(b, StringComparison.OrdinalIgnoreCase), (a, b) => a.StartsWith(b, StringComparison.OrdinalIgnoreCase), (a, b) => a.Contains(b, StringComparison.OrdinalIgnoreCase) })
        {
            var channels = places.SelectMany(p => p.Channels.Where(c => fit(c.Name, name.TrimStart('#'))).Select(c => (p.Scope, c.Id))).ToList();
            if (channels.Count == 1) return (channels[0].Scope, channels[0].Id, null);
            if (channels.Count > 1) return (null, null, $"More than one channel is called like \"{name}\"; name its room too (in:room) or type more of its name.");
        }
        return (null, null, $"No room, chat or channel is called \"{name}\".");
    }

    public static IReadOnlyList<SearchRow> Rows(IEnumerable<SearchHit> hits, IReadOnlyList<SearchPlace> places, DateTimeOffset now) =>
        hits.Select(h => Row(h, places, now)).ToList();

    private static SearchRow Row(SearchHit hit, IReadOnlyList<SearchPlace> places, DateTimeOffset now)
    {
        var place = places.FirstOrDefault(p => p.Scope == hit.Scope);
        var where = place?.Name ?? (hit.IsDirect ? "A chat" : "A room");
        // The first channel is the room itself; another one is named after it.
        if (hit.Channel is { } channel && channel != RoomChannels.DefaultText && place?.Channels.FirstOrDefault(c => c.Id == channel) is { Name.Length: > 0 } named)
            where += " · #" + named.Name.TrimStart('#');
        var sender = hit.Name.Length > 0 ? hit.Name : hit.From == "me" ? "You" : "";
        return new SearchRow(hit, where, sender, ListTime.Of(DateTimeOffset.FromUnixTimeMilliseconds(hit.Ts), now), Clean(hit.Snippet), Parts(hit.Snippet));
    }

    /// <summary>The snippet on one line, without the marks around what matched.</summary>
    public static string Clean(string snippet) =>
        string.Join(' ', snippet.Replace(SearchHit.MatchStart.ToString(), "").Replace(SearchHit.MatchEnd.ToString(), "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The snippet as runs: the words between <see cref="SearchHit.MatchStart"/> and <see cref="SearchHit.MatchEnd"/> are matches. White space is made one space as in <see cref="Clean"/>
    /// (a space at the edge of a run stays, so that runs put together read as <see cref="Clean"/> does), and a mark with no partner is ignored.
    /// </summary>
    public static IReadOnlyList<SnippetPart> Parts(string snippet)
    {
        var parts = new List<SnippetPart>();
        var text = new System.Text.StringBuilder();
        bool match = false, lastSpace = true;
        void Flush()
        {
            if (text.Length > 0) parts.Add(new SnippetPart(text.ToString(), match));
            text.Clear();
        }
        foreach (var c in snippet)
        {
            if (c == SearchHit.MatchStart) { if (!match) { Flush(); match = true; } }
            else if (c == SearchHit.MatchEnd) { if (match) { Flush(); match = false; } }
            else if (char.IsWhiteSpace(c)) { if (!lastSpace) text.Append(' '); lastSpace = true; }
            else { text.Append(c); lastSpace = false; }
        }
        Flush();
        // Trailing space at the very end goes, as Clean trims.
        if (parts.Count > 0) { var last = parts[^1]; parts[^1] = last with { Text = last.Text.TrimEnd() }; if (parts[^1].Text.Length == 0) parts.RemoveAt(parts.Count - 1); }
        return parts;
    }
}
