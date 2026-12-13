using Microsoft.Data.Sqlite;
using Yaparr.Chat;
using Yaparr.History.Sqlite;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Searching the messages a device holds: what is found, the filters, and that what leaves the history leaves the search.
public class HistorySearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-search-" + Guid.NewGuid().ToString("N"));
    private readonly PeerIdentity _a = PeerIdentity.Generate();
    private readonly PeerIdentity _b = PeerIdentity.Generate();
    private const string Room = "room", Other = "other", Second = "2222222222222222";
    private static readonly string Alice = new('a', 64);
    private static readonly long Day = 86_400_000L, Jan1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    public void Dispose()
    {
        _a.Dispose(); _b.Dispose();
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch (IOException) { }
    }

    public static TheoryData<string> Kinds => new() { "memory", "sqlite" };

    private (IChatHistoryStore Store, ISearchableHistory Search) Make(string kind)
    {
        IChatHistoryStore store = kind == "memory" ? new MemoryHistoryStore() : new SqliteHistoryStore(Path.Combine(_dir, "s.db"));
        return (store, (ISearchableHistory)store);
    }

    private string Say(IChatHistoryStore store, string text, long ts, string room = Room, string? chan = null, string name = "x", PeerIdentity? by = null)
    {
        var m = SignedMessage.Create(by ?? _a, room, name, text, ts, chan);
        string? target = MessageEnvelope.TryReadReaction(m.Text, out var reaction) ? reaction.Target : null;
        var key = SignedMessage.Key(m);
        store.Add(room, key, m, target);
        return key;
    }

    private static IReadOnlyList<SearchHit> Find(ISearchableHistory s, string query, string? scope = null, string? channel = null) =>
        s.Search(new SearchRequest(SearchQuery.Parse(query), scope, channel));

    [Fact]
    public void A_query_is_split_into_words_and_filters()
    {
        var q = SearchQuery.Parse("""lunch from:"Ann Lee" in:general after:2026-01-31 before:2026-03-01 "two words" """);
        Assert.Equal("lunch \"two words\"", q.Text);
        Assert.Equal("Ann Lee", q.From);
        Assert.Equal("general", q.In);
        Assert.Equal(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), q.After);
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), q.Before);
        // What is not a filter stays words.
        var odd = SearchQuery.Parse("from: after:soon http://x.y/z");
        Assert.Null(odd.From);
        Assert.Null(odd.After);
        Assert.Equal("from: after:soon http://x.y/z", odd.Text);
        Assert.True(SearchQuery.Parse("   ").IsEmpty);
        Assert.Equal("\"red\" \"fox\"*", SearchQuery.Parse("red fox").MatchExpression());
        Assert.Equal("\"red fox\"", SearchQuery.Parse("\"red fox\"").MatchExpression());
        Assert.Null(SearchQuery.Parse("--- !!").MatchExpression());
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Words_are_found_across_rooms_newest_first_and_a_word_being_typed_matches_by_its_start(string kind)
    {
        var (store, search) = Make(kind);
        using var _ = store as IDisposable;
        var old = Say(store, "Pictures of the lake", 1000);
        var recent = Say(store, "the lake house is booked", 3000, Other);
        Say(store, "nothing to see", 2000);

        Assert.Equal(new[] { recent, old }, Find(search, "LAKE").Select(h => h.Key));
        Assert.Equal(new[] { Other, Room }, Find(search, "lake").Select(h => h.Scope));
        Assert.Equal(new[] { old }, Find(search, "pict").Select(h => h.Key));          // by its start
        Assert.Equal(new[] { old }, Find(search, "lake pictures").Select(h => h.Key)); // every word
        Assert.Empty(Find(search, "lak house pictures"));
        Assert.Equal(new[] { recent }, Find(search, "\"lake house\"").Select(h => h.Key));
        Assert.Empty(Find(search, "\"house lake\""));                                   // not in that order, as a phrase
        Assert.Equal(new[] { old }, Find(search, "lake", Room).Select(h => h.Key));
        Assert.Single(search.Search(new SearchRequest(SearchQuery.Parse("lake"), Limit: 1)));
        Assert.Equal(new[] { old }, search.Search(new SearchRequest(SearchQuery.Parse("lake"), Skip: 1)).Select(h => h.Key));
        Assert.Empty(Find(search, ""));
        Assert.Empty(Find(search, "!!!"));
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Nothing_a_person_types_is_taken_for_search_syntax(string kind)
    {
        var (store, search) = Make(kind);
        using var _ = store as IDisposable;
        Say(store, "AND OR NOT (star) * ^ NEAR/2 - \"quoted\"", 1000);
        foreach (var query in new[] { "AND", "OR NOT", "(star", "*", "NEAR/2", "a OR", "\"", "col:umn", "x' --", "star)" })
            Find(search, query);       // must not throw
        Assert.Single(Find(search, "star"));
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Filters_by_author_channel_and_date(string kind)
    {
        var (store, search) = Make(kind);
        using var _ = store as IDisposable;
        var mine = Say(store, "meet at noon", Jan1 + Day, name: "Ann Lee", by: _a);
        var theirs = Say(store, "meet at six", Jan1 + 3 * Day, chan: Second, name: "Bob", by: _b);
        Say(store, "meet at nine", Jan1 + 5 * Day, name: "Bobby", by: _b);

        Assert.Equal(new[] { mine }, Find(search, "meet from:ann").Select(h => h.Key));
        Assert.Equal(2, Find(search, "meet from:bob").Count);                                   // the name starts with it
        Assert.Equal(new[] { theirs }, Find(search, "meet from:bob", Room, Second).Select(h => h.Key));
        Assert.Equal(2, Find(search, "from:bob").Count);                                        // filters alone
        Assert.DoesNotContain(theirs, Find(search, "meet", Room, RoomChannels.DefaultText).Select(h => h.Key));   // the first channel
        Assert.Contains(mine, Find(search, "meet", Room, RoomChannels.DefaultText).Select(h => h.Key));
        Assert.Equal(new[] { mine }, Find(search, "meet from:" + _a.Id.Value[..8]).Select(h => h.Key));     // an account id's start
        Assert.Equal(new[] { theirs }, Find(search, "meet after:2026-01-03 before:2026-01-05").Select(h => h.Key));
        Assert.Equal(new[] { mine }, Find(search, "meet before:2026-01-03").Select(h => h.Key));
        Assert.Empty(Find(search, "meet after:2026-02-01"));
        Assert.Empty(Find(search, "meet from:nobody"));
        Assert.Empty(Find(search, "from:%"));      // a wildcard is not one
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Only_what_a_person_wrote_is_searched(string kind)
    {
        var (store, search) = Make(kind);
        using var _ = store as IDisposable;
        var plain = Say(store, "hello world", 1000);
        var reply = Say(store, MessageEnvelope.Wrap("a reply about tea", plain, null), 2000);
        Say(store, MessageEnvelope.WrapReaction(plain, "👍", true), 3000);
        Say(store, MessageEnvelope.WrapStart(_a), 4000, chan: RoomChannels.StartMarker);

        Assert.Equal(new[] { reply }, Find(search, "tea").Select(h => h.Key));
        Assert.Equal("a reply about tea", Find(search, "tea").Single().Text);       // without the header
        Assert.Empty(Find(search, "yaparr"));
        Assert.Empty(Find(search, "env1"));
        Assert.Empty(Find(search, "👍"));
        Assert.Equal(2, Find(search, "from:x").Count);
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Direct_messages_are_found_with_the_chat_they_are_in(string kind)
    {
        var (store, search) = Make(kind);
        using var _ = store as IDisposable;
        var d = (IDirectHistoryStore)store;
        var r = new DirectRecord("m1", Alice, "Alice", false, 5000, "dinner on friday?");
        d.AddDirect(DirectHistory.Key(r), r, null);
        var mine = new DirectRecord("m2", Alice, "Me", true, 6000, "friday works");
        d.AddDirect(DirectHistory.Key(mine), mine, null);
        Say(store, "friday in the room", 1000);

        var hits = Find(search, "friday");
        Assert.Equal(3, hits.Count);
        Assert.Equal(new[] { Alice, Alice, null }, hits.Select(h => h.Peer));
        Assert.True(hits[0].IsDirect);
        Assert.Equal(DirectHistory.Key(mine), hits[0].Key);
        Assert.Equal(2, Find(search, "friday", "d:" + Alice).Count);
        Assert.Single(Find(search, "dinner friday", "d:" + Alice));
    }

    [Theory, MemberData(nameof(Kinds))]
    public void A_message_that_disappears_is_swept_out_of_the_search_too(string kind)
    {
        var (store, search) = Make(kind);
        using var _ = store as IDisposable;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var timed = MessageEnvelope.Wrap("vanishing words", null, null, disappearAfter: TimeSpan.FromHours(1));
        var soon = SignedMessage.Create(_a, Room, "x", timed, now - 3_600_000 + 60_000);
        Assert.True(store.Add(Room, SignedMessage.Key(soon), soon, null));
        Assert.Single(Find(search, "vanishing"));
        // The sweep is told it is a minute later, so nothing here depends on how fast the machine is.
        new RoomHistory(Room, store, 500, TimeSpan.FromDays(7)) { Now = () => now + 61_000 }.PurgeExpired();
        Assert.Empty(Find(search, "vanishing"));
    }

    [Theory, MemberData(nameof(Kinds))]
    public void The_hook_takes_messages_out_of_the_search(string kind)
    {
        var (store, search) = Make(kind);
        using var _ = store as IDisposable;
        var gone = Say(store, "secret plan", 1000);
        var kept = Say(store, "secret garden", 2000);
        Assert.Equal(1, search.PurgeFromSearch(Room, new[] { gone, "unknown" }));
        Assert.Equal(new[] { kept }, Find(search, "secret").Select(h => h.Key));
        search.RebuildSearch();      // made again from what is held
        Assert.Equal(2, Find(search, "secret").Count);
    }

    // What follows is what the SQLite store promises by itself: whatever takes a message out of the history takes it out of the search.

    [Fact]
    public void A_message_that_is_removed_is_not_found_whichever_way_it_was_removed()
    {
        using var store = new SqliteHistoryStore(Path.Combine(_dir, "r.db"));
        var local = Say(store, "weather report", 1000);
        var forecast = SignedMessage.Create(_a, Room, "x", "weather forecast", 2000, null);
        var moderated = SignedMessage.Key(forecast);
        store.Add(Room, moderated, forecast, null);
        var bulk = Say(store, "weather warning", 3000);
        var d = new DirectRecord("m1", Alice, "Alice", false, 5000, "weather chat");
        store.AddDirect(DirectHistory.Key(d), d, null);
        Assert.Equal(4, Find(store, "weather").Count);

        store.Remove(Room, new[] { local });
        Assert.DoesNotContain(local, Find(store, "weather").Select(h => h.Key));
        store.ApplyRemoved(Room, new[] { moderated });
        Assert.DoesNotContain(moderated, Find(store, "weather").Select(h => h.Key));
        store.ApplyRemoved(DirectRemovals.Prefix + Alice, new[] { DirectHistory.Key(d) });
        Assert.Equal(new[] { bulk }, Find(store, "weather").Select(h => h.Key));

        // Offered again, a message removed for good is not kept, so it is not found either.
        Assert.False(store.Add(Room, moderated, forecast, null));
        Assert.Equal(new[] { bulk }, Find(store, "weather").Select(h => h.Key));
    }

    [Fact]
    public void A_message_whose_words_change_is_found_by_the_new_words_only()
    {
        var path = Path.Combine(_dir, "e.db");
        using var store = new SqliteHistoryStore(path);
        var key = Say(store, "meet at the old pier", 1000);
        Assert.Single(Find(store, "pier"));

        // What an edit does to the row, from another connection (it has to have the function the triggers use, as every writer does).
        SQLitePCL.Batteries_V2.Init();
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            db.CreateFunction("search_text", (string? t) => SearchText.Of(t ?? ""), isDeterministic: true);
            Run(db, $"UPDATE messages SET body = 'meet at the new harbour' WHERE key = '{key}'");
        }
        Assert.Empty(Find(store, "pier"));
        Assert.Equal(key, Find(store, "harbour").Single().Key);

        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            db.CreateFunction("search_text", (string? t) => SearchText.Of(t ?? ""), isDeterministic: true);
            Run(db, "DELETE FROM messages");        // what the expiry of disappearing messages does
        }
        Assert.Empty(Find(store, "harbour"));
        Assert.Equal(0L, Count(path, "search_docs"));
        Assert.Equal(0L, Count(path, "search_fts_docsize"));
    }

    [Fact]
    public void The_index_is_encrypted_with_the_history_survives_a_restart_and_is_made_for_an_older_database()
    {
        var path = Path.Combine(_dir, "k.db");
        var key = Enumerable.Range(9, 32).Select(i => (byte)i).ToArray();
        string kept;
        using (var store = new SqliteHistoryStore(path, key)) kept = Say(store, "marmalade recipe", 1000);
        Assert.DoesNotContain("marmalade", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path)));
        using (var store = new SqliteHistoryStore(path, key)) Assert.Equal(kept, Find(store, "marmalade").Single().Key);

        // A database from before the search: no index, version 5.
        var old = Path.Combine(_dir, "old.db");
        using (var store = new SqliteHistoryStore(old)) Say(store, "marmalade again", 1000);
        SqliteConnection.ClearAllPools();
        using (var db = new SqliteConnection($"Data Source={old};Pooling=False"))
        {
            db.Open();
            foreach (var sql in new[] { "DROP TRIGGER messages_search_ai", "DROP TRIGGER messages_search_ad", "DROP TRIGGER messages_search_au",
                                        "DROP TRIGGER direct_search_ai", "DROP TRIGGER direct_search_ad", "DROP TRIGGER direct_search_au",
                                        "DROP TABLE search_fts", "DROP TABLE search_docs", "PRAGMA user_version = 5" }) Run(db, sql);
        }
        using (var store = new SqliteHistoryStore(old)) Assert.Equal("marmalade again", Find(store, "marmalade").Single().Text);
    }

    private static void Run(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Count(string path, string table)
    {
        using var db = new SqliteConnection($"Data Source={path};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {table}";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
