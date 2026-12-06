using Microsoft.Data.Sqlite;
using Yaparr.Chat;

namespace Yaparr.History.Sqlite;

/// <summary>
/// The full-text index of the history (SQLite FTS5), inside the same encrypted database, so it shows nothing the messages do not.
/// <c>search_docs</c> holds the words of every message that has some (<see cref="SearchText.Of"/>: no reactions, no start records, no files)
/// with where it is, and <c>search_fts</c> is the index over it. Both are kept by <b>triggers</b> on <c>messages</c> and <c>direct</c>, not by the code that
/// writes them: whatever deletes a message (removal, a moderator, the account's removals, the disappearing of old messages, an author's delete) or changes its words
/// (an edit) takes it out of the search, or puts the new words in, in the same transaction, so there is no path that forgets to. The triggers use the function
/// <c>search_text</c>, which every connection that writes to the history has to register (<see cref="Register"/>).
/// </summary>
internal static class SearchIndex
{
    public static void Register(SqliteConnection db) =>
        db.CreateFunction("search_text", (string? text) => SearchText.Of(text ?? ""), isDeterministic: true);

    public static void Create(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        void Exec(string sql)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
        bool exists;
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'search_docs'";
            exists = Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }
        if (!exists)
        {
            Exec("""
                CREATE TABLE search_docs(
                    id INTEGER PRIMARY KEY, scope TEXT NOT NULL, chan TEXT NOT NULL, key TEXT NOT NULL, author TEXT NOT NULL, name TEXT NOT NULL,
                    ts INTEGER NOT NULL, body TEXT NOT NULL, UNIQUE(scope, key));
                CREATE INDEX search_docs_by_ts ON search_docs(ts);
                CREATE VIRTUAL TABLE search_fts USING fts5(body, content = 'search_docs', content_rowid = 'id', tokenize = 'unicode61 remove_diacritics 2');
                CREATE TRIGGER search_docs_ai AFTER INSERT ON search_docs BEGIN
                    INSERT INTO search_fts(rowid, body) VALUES (new.id, new.body);
                END;
                CREATE TRIGGER search_docs_ad AFTER DELETE ON search_docs BEGIN
                    INSERT INTO search_fts(search_fts, rowid, body) VALUES ('delete', old.id, old.body);
                END;
                CREATE TRIGGER search_docs_au AFTER UPDATE ON search_docs BEGIN
                    INSERT INTO search_fts(search_fts, rowid, body) VALUES ('delete', old.id, old.body);
                    INSERT INTO search_fts(rowid, body) VALUES (new.id, new.body);
                END;
                """);
            // A message is searched when it is a message (not a reaction, not the room's start record) with words in it. A trigger takes the old entry out first and
            // puts the new one in, so an edit (the words changed) replaces it, and a delete leaves nothing.
            string Put(string table) => table == "messages"
                ? $"INSERT INTO search_docs(scope, chan, key, author, name, ts, body) SELECT new.room, new.chan, new.key, new.author, new.name, new.ts, search_text(new.body) WHERE new.target IS NULL AND new.chan <> '{RoomChannels.StartMarker}' AND search_text(new.body) <> '';"
                : "INSERT INTO search_docs(scope, chan, key, author, name, ts, body) SELECT 'd:' || new.peer, '', new.key, CASE WHEN new.mine = 1 THEN 'me' ELSE new.peer END, new.name, new.ts, search_text(new.body) WHERE new.target IS NULL AND search_text(new.body) <> '';";
            foreach (var (table, scope) in new[] { ("messages", "old.room"), ("direct", "'d:' || old.peer") })
            {
                var newScope = scope.Replace("old.", "new.");
                var columns = table == "messages" ? "body, chan, target, name, ts" : "body, target, name, ts, mine";
                Exec($"""
                    CREATE TRIGGER {table}_search_ai AFTER INSERT ON {table} BEGIN
                        DELETE FROM search_docs WHERE scope = {newScope} AND key = new.key;
                        {Put(table)}
                    END;
                    CREATE TRIGGER {table}_search_ad AFTER DELETE ON {table} BEGIN
                        DELETE FROM search_docs WHERE scope = {scope} AND key = old.key;
                    END;
                    CREATE TRIGGER {table}_search_au AFTER UPDATE OF {columns} ON {table} BEGIN
                        DELETE FROM search_docs WHERE scope = {scope} AND key = old.key;
                        {Put(table)}
                    END;
                    """);
            }
            // The messages already held.
            Exec($"""
                INSERT INTO search_docs(scope, chan, key, author, name, ts, body)
                    SELECT room, chan, key, author, name, ts, search_text(body) FROM messages
                    WHERE target IS NULL AND chan <> '{RoomChannels.StartMarker}' AND search_text(body) <> '';
                INSERT INTO search_docs(scope, chan, key, author, name, ts, body)
                    SELECT 'd:' || peer, '', key, CASE WHEN mine = 1 THEN 'me' ELSE peer END, name, ts, search_text(body) FROM direct
                    WHERE target IS NULL AND search_text(body) <> '';
                """);
        }
        tx.Commit();
    }
}
