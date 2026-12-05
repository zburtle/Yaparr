using Microsoft.Data.Sqlite;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.History.Sqlite;
using Yaparr.Identity;

namespace Yaparr.Tests;

// What could still stop the app at startup: empty entries in saved files, a history database damaged inside, and what the person is told when a start fails.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class StartupSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-startup-" + Guid.NewGuid().ToString("N"));
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    public StartupSafetyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Empty_entries_in_saved_files_do_not_stop_a_start_or_a_join()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        var key = RoomKey.Generate(identity.AccountId);
        var notes = new List<string>();
        ChatNodeOptions Options() => new()
        {
            Identity = identity,
            DisplayName = "owner",
            RolesDirectory = Path.Combine(_dir, "roles"),
            SoundboardDirectory = Path.Combine(_dir, "soundboards"),
            DirectHistoryDirectory = Path.Combine(_dir, "direct"),
            FilesDirectory = Path.Combine(_dir, "files"),
            AttachmentDirectory = Path.Combine(_dir, "attachments"),
            AvatarDirectory = Path.Combine(_dir, "avatars"),
            AccountStatePath = Path.Combine(_dir, "account.json"),
            PeerCachePath = Path.Combine(_dir, "peers.json"),
            WakePeersPath = Path.Combine(_dir, "wake-peers.json"),
            DiscoveryFactory = mux => hub.CreateClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, mux.LocalPort)),
            Network = TestUtil.FastNetwork,
            Log = line => { lock (notes) notes.Add(line); },
        };
        string id;
        using (var first = new ChatNode(Options())) id = (await first.JoinRoomAsync(key, "lobby")).Key;

        void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_dir, path))!);
            File.WriteAllText(Path.Combine(_dir, path), text);
        }
        foreach (var kind in new[] { "roles", "mod", "channels", "roster", "pqkeys" }) Write($"roles/{id}.{kind}.json", "[null]");
        Write($"roles/{id}.rekey.dat", """{ "Package": null, "Previous": null, "At": null }""");
        Write("roles/signing-keys.json", "[null]");
        foreach (var kind in new[] { "sounds", "gifs" }) Write($"soundboards/{id}.{kind}.json", "[null]");
        Write($"soundboards/{id}.playlist.json", "null");
        Write("soundboards/other.sounds.json", "[null]");
        Write("soundboards/other.gifs.json", "[null]");
        Write("direct/pending.json", """[null, {}]""");
        Write("files/files.json", """{ "Shared": [null], "Downloads": [null] }""");
        Write("avatars/claims.json", "[null]");
        Write("account.json", "[null]");
        Write("peers.json", """{ "a": null, "b": [null, {}] }""");
        Write("wake-peers.json", """[null, {}]""");
        Write("own-devices.json", "[null]");

        using var again = new ChatNode(Options());
        again.Start();
        var room = await again.JoinRoomAsync(RoomKey.Parse(key.ToString()), "lobby");

        Assert.Equal(RoomRole.Owner, room.MyRole);
        Assert.NotEmpty(again.StoredDirectChats);
    }

    private string MakeHistory(int messages)
    {
        var path = Path.Combine(_dir, "history.db");
        using var author = PeerIdentity.Generate();
        var signed = SignedMessage.Create(author, "room", "x", new string('m', 600), 1000, null);
        using (var store = new SqliteHistoryStore(path, Key))
            store.AddMany("room", Enumerable.Range(0, messages).Select(i => ($"{i:D6}", signed with { Ts = 1000 + i }, (string?)null)));
        return path;
    }

    private static void Damage(string path, long at)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write);
        file.Position = at;
        file.Write(Enumerable.Repeat((byte)0x5A, 4096).ToArray());
    }

    [Fact]
    public void A_sound_history_is_left_alone()
    {
        var path = MakeHistory(50);
        var before = File.ReadAllBytes(path);

        Assert.Equal(HistoryState.Fine, HistoryHealth.CheckAndRepair(path, Key).State);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void What_can_be_read_of_a_damaged_history_is_kept_and_the_old_file_set_aside()
    {
        var path = MakeHistory(2000);
        Damage(path, new FileInfo(path).Length / 8192 * 4096);      // a page in the middle

        var result = HistoryHealth.CheckAndRepair(path, Key);

        Assert.Equal(HistoryState.Salvaged, result.State);
        Assert.InRange(result.Saved, 1, 2000);
        Assert.True(File.Exists(path + ".damaged"));
        Assert.Equal(HistoryState.Fine, HistoryHealth.CheckAndRepair(path, Key).State);
        using var store = new SqliteHistoryStore(path, Key);
        Assert.NotEmpty(store.Newest("room", 10));
    }

    [Fact]
    public void A_file_that_does_not_open_is_left_to_the_opening()
    {
        var path = Path.Combine(_dir, "history.db");
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, 8192).ToArray());

        Assert.Equal(HistoryState.NotChecked, HistoryHealth.CheckAndRepair(path, Key).State);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void The_startup_check_looks_at_the_history_now_and_then_and_when_asked()
    {
        var data = new AppData(Path.Combine(_dir, "profile"));
        var cipher = HistoryCipher.LoadOrCreate(Path.Combine(data.Directory, "history.key"));
        using (var store = data.OpenHistoryStore(cipher)) { }
        var stamp = Path.Combine(data.Directory, "history-checked.txt");

        ProfileCheck.Run(data);
        Assert.True(File.Exists(stamp));
        var first = File.ReadAllText(stamp);

        ProfileCheck.Run(data);
        Assert.Equal(first, File.ReadAllText(stamp));      // not again so soon

        ProfileCheck.WantHistoryCheck(data.Directory);
        ProfileCheck.Run(data);
        Assert.NotEqual(first, File.ReadAllText(stamp));
        Assert.False(File.Exists(Path.Combine(data.Directory, "history-check.wanted")));
    }

    [Fact]
    public void A_failed_start_says_what_to_do_and_a_history_error_asks_for_a_check()
    {
        Assert.Contains("disk is not full", StartupFailure.Describe(new UnauthorizedAccessException("denied"), _dir));
        Assert.Contains("Do not delete", StartupFailure.Describe(new InvalidOperationException("odd"), _dir));
        Assert.False(File.Exists(Path.Combine(_dir, "history-check.wanted")));

        Assert.Contains("message history", StartupFailure.Describe(new SqliteException("malformed", 11), _dir));
        Assert.True(File.Exists(Path.Combine(_dir, "history-check.wanted")));
    }
}
