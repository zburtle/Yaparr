using Microsoft.Data.Sqlite;
using Yaparr.Chat;

namespace Yaparr.History.Sqlite;

public sealed partial class SqliteHistoryStore
{
    public IReadOnlyList<SearchHit> Search(SearchRequest request)
    {
        var q = request.Query;
        if (q.IsEmpty || request.Limit <= 0) return Array.Empty<SearchHit>();
        var match = q.MatchExpression();
        // A request with words that have nothing in them to look for (only punctuation) finds nothing, rather than everything.
        if (match == null && q.Text.Length > 0) return Array.Empty<SearchHit>();

        var where = new List<string>();
        if (match != null) where.Add("search_fts MATCH $m");
        if (request.Scope != null) where.Add("d.scope = $s");
        if (request.Channel != null) where.Add("d.chan = $c");
        if (q.From != null) where.Add("(instr(lower(d.name), lower($f)) > 0 OR d.author LIKE $f || '%' ESCAPE '\\')");
        if (q.After != null) where.Add("d.ts >= $a");
        if (q.Before != null) where.Add("d.ts < $b");

        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"""
                SELECT d.scope, d.chan, d.key, d.author, d.name, d.ts, d.body,
                       {(match != null ? "snippet(search_fts, 0, char(2), char(3), '…', 16)" : "d.body")}
                FROM {(match != null ? "search_fts JOIN search_docs d ON d.id = search_fts.rowid" : "search_docs d")}
                WHERE {string.Join(" AND ", where)}
                ORDER BY d.ts DESC, d.key DESC LIMIT $n OFFSET $o
                """;
            if (match != null) cmd.Parameters.AddWithValue("$m", match);
            if (request.Scope != null) cmd.Parameters.AddWithValue("$s", request.Scope);
            if (request.Channel != null) cmd.Parameters.AddWithValue("$c", request.Channel == RoomChannels.DefaultText ? "" : request.Channel);
            if (q.From != null) cmd.Parameters.AddWithValue("$f", q.From.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_"));
            if (q.After != null) cmd.Parameters.AddWithValue("$a", q.After.Value);
            if (q.Before != null) cmd.Parameters.AddWithValue("$b", q.Before.Value);
            cmd.Parameters.AddWithValue("$n", request.Limit);
            cmd.Parameters.AddWithValue("$o", Math.Max(0, request.Skip));
            using var r = cmd.ExecuteReader();
            var hits = new List<SearchHit>();
            while (r.Read())
                hits.Add(new SearchHit(r.GetString(0), r.GetString(1) is { Length: > 0 } chan ? chan : null, r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.GetString(6), r.GetString(7)));
            return hits;
        }
    }

    public int PurgeFromSearch(string scope, IReadOnlyCollection<string> keys)
    {
        int purged = 0;
        lock (_gate)
            foreach (var part in keys.Distinct().Chunk(Chunk))
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = $"DELETE FROM search_docs WHERE scope = $s AND key IN ({Marks(part.Length)})";
                cmd.Parameters.AddWithValue("$s", scope);
                for (int i = 0; i < part.Length; i++) cmd.Parameters.AddWithValue("$" + i, part[i]);
                purged += cmd.ExecuteNonQuery();
            }
        return purged;
    }

    public void RebuildSearch()
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            foreach (var sql in new[] { "DELETE FROM search_docs", "INSERT INTO search_fts(search_fts) VALUES ('rebuild')" })
            {
                using var cmd = _db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            // The delete above took every entry out through the triggers; this puts the held messages back in.
            Exec($"""
                INSERT INTO search_docs(scope, chan, key, author, name, ts, body)
                    SELECT room, chan, key, author, name, ts, search_text(body) FROM messages
                    WHERE target IS NULL AND chan <> '{RoomChannels.StartMarker}' AND search_text(body) <> '';
                INSERT INTO search_docs(scope, chan, key, author, name, ts, body)
                    SELECT 'd:' || peer, '', key, CASE WHEN mine = 1 THEN 'me' ELSE peer END, name, ts, search_text(body) FROM direct
                    WHERE target IS NULL AND search_text(body) <> '';
                """);
        }
    }
}
