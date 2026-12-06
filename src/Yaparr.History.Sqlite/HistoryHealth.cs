using Microsoft.Data.Sqlite;

namespace Yaparr.History.Sqlite;

public enum HistoryState
{
    /// <summary>It could not be looked at just now (in use, no room on the disk) or does not open at all, which <see cref="SqliteHistoryStore.Open"/> deals with.</summary>
    NotChecked,
    Fine,
    /// <summary>Only the indexes were wrong; they were made again and nothing was lost.</summary>
    Reindexed,
    /// <summary>What could be read was copied into a new database; the damaged one was kept aside.</summary>
    Salvaged,
}

public sealed record HistoryResult(HistoryState State, long Saved = 0);

/// <summary>
/// Looks over the history database, which can open and still be damaged further in, so that reading it fails later. Damaged indexes are made again; failing
/// that, every row that can still be read goes into a new database and the damaged file is kept as <c>.damaged</c>.
/// </summary>
public static class HistoryHealth
{
    // The tables and the order of their keys, to read each from the other end too.
    private static readonly (string Table, string Backwards)[] Tables = { ("messages", "room DESC, key DESC"), ("direct", "peer DESC, key DESC"), ("removed", "room DESC, key DESC") };

    static HistoryHealth() => SQLitePCL.Batteries_V2.Init();

    // Busy, locked, out of memory, read only, disk full, cannot open: nothing wrong with what is in the file.
    internal static bool IsPassing(SqliteException ex) => ex.SqliteErrorCode is 5 or 6 or 7 or 8 or 13 or 14;

    public static HistoryResult CheckAndRepair(string path, byte[] key, Action<string>? log = null)
    {
        if (!File.Exists(path)) return new(HistoryState.NotChecked);
        try
        {
            using (var db = Connect(path, key))
            {
                // Fails for a file that is not a database or a key that is not its key.
                using (var open = Command(db, "SELECT count(*) FROM sqlite_master")) open.ExecuteScalar();
                if (IsSound(db)) return new(HistoryState.Fine);
                log?.Invoke("the history database is damaged");
                try
                {
                    using var reindex = Command(db, "REINDEX");
                    reindex.ExecuteNonQuery();
                    if (IsSound(db))
                    {
                        log?.Invoke("its indexes were made again; nothing was lost");
                        return new(HistoryState.Reindexed);
                    }
                }
                catch (SqliteException ex) when (!IsPassing(ex)) { }
            }
            return Salvage(path, key, log);
        }
        catch (SqliteException ex)
        {
            log?.Invoke("could not check the history database: " + ex.Message);
            return new(HistoryState.NotChecked);
        }
    }

    private static SqliteConnection Connect(string path, byte[] key)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        try
        {
            db.Open();
            SearchIndex.Register(db);
            using var cmd = Command(db, $"PRAGMA key = \"x'{Convert.ToHexString(key)}'\"");
            cmd.ExecuteNonQuery();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection db, string sql)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    private static bool IsSound(SqliteConnection db)
    {
        try
        {
            using var cmd = Command(db, "PRAGMA quick_check(1)");
            return cmd.ExecuteScalar() is "ok";
        }
        catch (SqliteException ex) when (!IsPassing(ex)) { return false; }
    }

    private static HistoryResult Salvage(string path, byte[] key, Action<string>? log)
    {
        var fresh = path + ".new";
        File.Delete(fresh);
        new SqliteHistoryStore(fresh, key).Dispose();       // the empty tables
        long saved = 0;
        using (var from = Connect(path, key))
        using (var to = Connect(fresh, key))
        {
            foreach (var (table, backwards) in Tables)
            {
                // Reading stops at the first damaged place; reading again from the other end reaches what lies beyond it.
                saved += Copy(from, to, table, $"SELECT * FROM {table}", log);
                saved += Copy(from, to, table, $"SELECT * FROM {table} ORDER BY {backwards}", log);
            }
        }
        var aside = path + ".damaged";
        if (File.Exists(aside)) aside = $"{path}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.damaged";
        File.Move(path, aside);
        // A journal belongs to the file it was written for, never to the new one.
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
            if (File.Exists(path + suffix)) File.Move(path + suffix, aside + suffix, overwrite: true);
        File.Move(fresh, path);
        log?.Invoke($"{saved} row(s) of history were saved into a new database; the damaged one is kept as {Path.GetFileName(aside)}");
        return new(HistoryState.Salvaged, saved);
    }

    private static long Copy(SqliteConnection from, SqliteConnection to, string table, string query, Action<string>? log)
    {
        long added = 0;
        using var transaction = to.BeginTransaction();
        SqliteCommand? insert = null;
        try
        {
            using var read = Command(from, query);
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                if (insert == null)
                {
                    var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                    insert = Command(to, $"INSERT OR IGNORE INTO {table}({string.Join(", ", columns.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => "$" + i))})");
                    insert.Transaction = transaction;
                    for (int i = 0; i < columns.Count; i++) insert.Parameters.Add(new SqliteParameter("$" + i, null));
                }
                for (int i = 0; i < reader.FieldCount; i++) insert.Parameters["$" + i].Value = reader.GetValue(i);
                try { added += insert.ExecuteNonQuery(); }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { }     // a row damaged so that it breaks the table's rules
            }
        }
        catch (SqliteException ex) when (!IsPassing(ex)) { log?.Invoke($"reading {table} stopped at a damaged place: {ex.Message}"); }
        finally { insert?.Dispose(); }
        transaction.Commit();
        return added;
    }
}
