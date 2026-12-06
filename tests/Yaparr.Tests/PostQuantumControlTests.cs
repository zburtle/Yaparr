using System.Text.Json;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Post-quantum signatures on room control, required from people whose key is remembered (docs/post-quantum-signatures.md, stage 2).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class PostQuantumControlTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yaparr-pqc-" + Guid.NewGuid().ToString("N"));
    private readonly PeerIdentity _owner = PeerIdentity.Generate();
    private readonly RoomKey _key;

    public PostQuantumControlTests() => _key = RoomKey.Generate(_owner.AccountId);

    public void Dispose()
    {
        _owner.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private ChatNode Owner(string directory, bool postQuantum = true) => TestUtil.NewNode(_hub, "owner", identity: PeerIdentity.Import(_owner.Export()),
        rolesDirectory: directory, network: new PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = postQuantum });

    private ChatNode Member(string name) => TestUtil.NewNode(_hub, name, rolesDirectory: Dir(name));

    private Task<ChatRoom> Join(ChatNode node) => node.JoinRoomAsync(RoomKey.Parse(_key.ToString()), "lobby");

    private static async Task Together(ChatRoom a, ChatRoom b) =>
        await TestUtil.WaitFor(() => a.Members.Count > 0 && b.Members.Count > 0, 20_000);

    private T[] Stored<T>(string directory, string kind)
    {
        var path = Directory.Exists(directory) ? Directory.GetFiles(directory, "*." + kind + ".json").SingleOrDefault() : null;
        if (path == null) return Array.Empty<T>();
        try { return JsonSerializer.Deserialize<T[]>(File.ReadAllBytes(path), Json) ?? Array.Empty<T>(); }
        catch (Exception ex) when (ex is IOException or JsonException) { return Array.Empty<T>(); }
    }

    // A channel signed the old way only, as an older version made it, or as a forger of ECDSA would.
    private StoredChannel Unsigned(string name, string id) =>
        SignedChannel.Create(_owner, _key.RoomId, id, name, ChannelKind.Text, 2, false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private void Put(string directory, params StoredChannel[] channels) =>
        File.WriteAllBytes(Path.Combine(directory, _key.RoomId + ".channels.json"), JsonSerializer.SerializeToUtf8Bytes(channels, Json));

    private static bool Has(ChatRoom room, string channel) => room.Channels.Any(c => c.Name == channel);

    // The member meets the owner, so remembers the key, and the owner goes away again.
    private async Task Pin(ChatNode member, ChatRoom room, string ownerDirectory)
    {
        using var owner = Owner(ownerDirectory);
        var ro = await Join(owner);
        await Together(ro, room);
        await TestUtil.WaitFor(() => member.ConnectedPeers.Any(p => p.PostQuantumIdentity == PostQuantumIdentity.Verified), 15_000);
        ro.CreateChannel("first", ChannelKind.Text);
        await TestUtil.WaitFor(() => Has(room, "first"), 15_000);
    }

    [Fact]
    public async Task A_changed_key_is_shown_and_trusting_it_brings_what_was_refused()
    {
        using var bob = Member("bob");
        var rb = await Join(bob);
        await Pin(bob, rb, Dir("owner"));
        await TestUtil.WaitFor(() => bob.ConnectedPeers.Count == 0, 20_000);
        Assert.Empty(bob.GetChangedKeys(rb));

        // The owner back with the same identity and a new ML-DSA key, as after restoring a backup from before they had one.
        using var again = Owner(Dir("again"));
        var ro = await Join(again);
        await Together(ro, rb);
        ro.CreateChannel("films", ChannelKind.Text);
        await TestUtil.WaitFor(() => bob.GetChangedKeys(rb).Count == 1, 15_000);
        await Task.Delay(500);
        Assert.False(Has(rb, "films"));
        Assert.Equal(again.AccountId, bob.GetChangedKeys(rb)[0].Account);
        Assert.Contains("owner", ChangedKeyNotice.Text(bob.GetChangedKeys(rb)));

        Assert.True(bob.TrustNewPostQuantumKey(again.AccountId));
        Assert.Empty(bob.GetChangedKeys(rb));
        await TestUtil.WaitFor(() => Has(rb, "films"), 15_000);
    }

    [Fact]
    public async Task Trusting_a_changed_key_also_brings_a_new_room_key_that_was_refused()
    {
        using var bob = Member("bob");
        var rb = await Join(bob);
        await Pin(bob, rb, Dir("owner"));
        await TestUtil.WaitFor(() => bob.ConnectedPeers.Count == 0, 20_000);

        using var again = Owner(Dir("again"));
        var ro = await Join(again);
        await Together(ro, rb);
        await TestUtil.WaitFor(() => bob.GetChangedKeys(rb).Count == 1, 15_000);
        ro.RotateSecret(new[] { bob.AccountId });
        await Task.Delay(1000);
        Assert.Equal(0, rb.Epoch);
        // The owner has moved on to the new key, so is no longer a member here, and is still named.
        Assert.Single(bob.GetChangedKeys(rb));

        Assert.True(bob.TrustNewPostQuantumKey(again.AccountId));
        await TestUtil.WaitFor(() => rb.Epoch == 1, 20_000);
    }

    [Fact]
    public async Task The_owners_orders_are_signed_and_kept_with_the_signature()
    {
        using var owner = Owner(Dir("owner"));
        using var bob = Member("bob");
        var ro = await Join(owner);
        var rb = await Join(bob);
        await Together(ro, rb);

        ro.SetAdmin(bob.AccountId, true);
        ro.CreateChannel("films", ChannelKind.Text);
        ro.Ban(PeerIdentity.Generate().AccountId, "nobody");
        await TestUtil.WaitFor(() => rb.RoleOf(bob.AccountId) == RoomRole.Admin && Has(rb, "films") && rb.Banned.Count == 1, 20_000);

        var at = Path.Combine(_root, "bob");
        Assert.NotEmpty(Stored<StoredRole>(at, "roles").Single().Pq!);
        Assert.NotEmpty(Stored<StoredChannel>(at, "channels").Single().Pq!);
        Assert.NotEmpty(Stored<StoredMod>(at, "mod").Single().Pq!);
        Assert.Single(JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(Path.Combine(at, "signing-keys.json")), Json)!);
    }

    [Fact]
    public async Task An_unsigned_order_from_someone_whose_key_is_remembered_is_refused()
    {
        using var bob = Member("bob");
        var rb = await Join(bob);
        await Pin(bob, rb, Dir("owner"));
        await TestUtil.WaitFor(() => bob.ConnectedPeers.Count == 0, 20_000);

        var forged = Dir("forger");
        Put(forged, Unsigned("forged", "00000000000000aa"));
        using var forger = Owner(forged, postQuantum: false);
        var rf = await Join(forger);
        await Together(rf, rb);
        await Task.Delay(1500);
        Assert.False(Has(rb, "forged"));
        Assert.True(Has(rb, "first"));
    }

    [Fact]
    public async Task An_order_signed_with_another_key_is_refused()
    {
        using var bob = Member("bob");
        var rb = await Join(bob);
        await Pin(bob, rb, Dir("owner"));
        await TestUtil.WaitFor(() => bob.ConnectedPeers.Count == 0, 20_000);

        // The same ECDSA identity with none of its account state, so with an ML-DSA key of its own.
        using var other = Owner(Dir("other"));
        var ro = await Join(other);
        await Together(ro, rb);
        ro.CreateChannel("forged", ChannelKind.Text);
        ro.RotateSecret(new[] { bob.AccountId });
        await Task.Delay(1500);
        Assert.False(Has(rb, "forged"));
        Assert.Equal(0, rb.Epoch);
    }

    [Fact]
    public async Task An_unsigned_order_is_taken_from_someone_whose_key_is_not_known()
    {
        var old = Dir("owner");
        Put(old, Unsigned("old", "00000000000000aa"));
        using var owner = Owner(old, postQuantum: false);
        using var bob = Member("bob");
        var ro = await Join(owner);
        var rb = await Join(bob);
        await Together(ro, rb);
        await TestUtil.WaitFor(() => Has(rb, "old"), 15_000);
    }

    [Fact]
    public async Task An_updated_owner_signs_what_they_ordered_before_and_those_holding_it_take_the_signature()
    {
        var channel = Unsigned("old", "00000000000000aa");
        var mine = Dir("owner");
        Put(mine, channel);
        var theirs = Dir("bob");
        Put(theirs, channel);

        using var bob = Member("bob");
        var rb = await Join(bob);
        Assert.True(Has(rb, "old"));
        using var owner = Owner(mine);
        var ro = await Join(owner);
        await Together(ro, rb);
        await TestUtil.WaitFor(() => Stored<StoredChannel>(theirs, "channels") is [{ Pq.Length: > 0 }], 20_000);
        Assert.True(Has(rb, "old"));
    }

    [Fact]
    public async Task A_signed_order_passed_on_by_another_member_is_taken_by_someone_who_knows_the_key()
    {
        var ownerDirectory = Dir("owner");
        using var bob = Member("bob");
        using var carol = Member("carol");

        // Carol meets the owner somewhere else, and so remembers the key without being given this room's records.
        using (var owner = Owner(ownerDirectory))
        {
            await owner.JoinRoomAsync("elsewhere");
            await carol.JoinRoomAsync("elsewhere");
            await TestUtil.WaitFor(() => carol.ConnectedPeers.Any(p => p.PostQuantumIdentity == PostQuantumIdentity.Verified), 20_000);
            var rb = await Join(bob);
            var ro = await Join(owner);
            await Together(ro, rb);
            ro.CreateChannel("films", ChannelKind.Text);
            await TestUtil.WaitFor(() => Has(rb, "films"), 15_000);
        }

        var rc = await Join(carol);
        await TestUtil.WaitFor(() => Has(rc, "films"), 20_000);
        // The channel shows as soon as it is held; the file it is kept in is written a moment later.
        var carolDirectory = Path.Combine(_root, "carol");
        await TestUtil.WaitFor(() => Stored<StoredChannel>(carolDirectory, "channels").Length == 1, 10_000);
        Assert.NotEmpty(Stored<StoredChannel>(carolDirectory, "channels").Single().Pq!);
    }
}
