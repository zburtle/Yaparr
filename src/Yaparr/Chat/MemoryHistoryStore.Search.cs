namespace Yaparr.Chat;

// The search of a store in memory: it looks at every message, which is fine for the few a node without a store holds, and for tests.
public sealed partial class MemoryHistoryStore
{
    private readonly HashSet<(string Scope, string Key)> _notSearched = new();

    public IReadOnlyList<SearchHit> Search(SearchRequest request)
    {
        var q = request.Query;
        if (q.IsEmpty || request.Limit <= 0) return Array.Empty<SearchHit>();
        var match = q.MatchExpression();
        // Words with nothing in them to look for (only punctuation) find nothing, rather than everything.
        if (match == null && q.Text.Length > 0) return Array.Empty<SearchHit>();
        var words = (match ?? "").Split('"', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(w => w != "*" && w.Length > 0).ToArray();
        var hits = new List<SearchHit>();
        lock (_gate)
        {
            foreach (var (room, messages) in _rooms)
                foreach (var (key, (m, target)) in messages)
                    if (target == null && m.Chan != RoomChannels.StartMarker)
                        Consider(hits, request, words, room, m.Chan ?? "", key, m.From, m.Name, m.Ts, m.Text);
            foreach (var (peer, chat) in _chats)
                foreach (var (key, (r, target)) in chat)
                    if (target == null)
                        Consider(hits, request, words, DirectRemovals.Prefix + peer, null, key, r.Mine ? "me" : peer, r.Name, r.Ts, r.Text);
        }
        return hits.OrderByDescending(h => h.Ts).ThenByDescending(h => h.Key, StringComparer.Ordinal).Skip(request.Skip).Take(request.Limit).ToList();
    }

    private void Consider(List<SearchHit> hits, SearchRequest request, string[] words, string scope, string? channel, string key, string author, string name, long ts, string stored)
    {
        var q = request.Query;
        if (request.Scope != null && request.Scope != scope) return;
        if (request.Channel != null && (channel ?? "") != (request.Channel == RoomChannels.DefaultText ? "" : request.Channel)) return;
        if (q.From != null && !(name.Contains(q.From, StringComparison.OrdinalIgnoreCase) || author.StartsWith(q.From, StringComparison.OrdinalIgnoreCase))) return;
        if (q.After is { } after && ts < after || q.Before is { } before && ts >= before) return;
        if (_notSearched.Contains((scope, key))) return;
        var text = SearchText.Of(stored);
        if (text.Length == 0 || !words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase))) return;
        hits.Add(new SearchHit(scope, string.IsNullOrEmpty(channel) ? null : channel, key, author, name, ts, text, text));
    }

    public int PurgeFromSearch(string scope, IReadOnlyCollection<string> keys)
    {
        lock (_gate)
        {
            var held = scope.StartsWith(DirectRemovals.Prefix, StringComparison.Ordinal) ? Chat(scope[DirectRemovals.Prefix.Length..]).Keys.ToHashSet() : Room(scope).Keys.ToHashSet();
            return keys.Distinct().Count(k => held.Contains(k) && _notSearched.Add((scope, k)));
        }
    }

    public void RebuildSearch()
    {
        lock (_gate) _notSearched.Clear();
    }
}
