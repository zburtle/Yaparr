using System.Text.Json;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Post-quantum signatures on sounds, GIFs, playlists and profile pictures (docs/post-quantum-signatures.md, stage 3).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public sealed class PostQuantumContentTests : IDisposable
{
    private readonly InMemoryDiscoveryHub _hub = new();
    private readonly PeerIdentity _writer = PeerIdentity.Generate();

    public void Dispose() => _writer.Dispose();

    private ChatNode Writer() => TestUtil.NewNode(_hub, "writer", identity: PeerIdentity.Import(_writer.Export()));

    private static byte[] Png(int width)
    {
        var b = new byte[64];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(b, 0);
        b[19] = (byte)width;
        b[23] = 8;
        return b;
    }

    private static SoundClip Clip() => SoundClip.FromPcm(Enumerable.Range(0, 24000).Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * 440 * i / 48000))).ToArray());

    private static PlaylistDraft Film(string id) => new(id, "A film", "", "movie", 1000, null);

    private static Task Together(ChatRoom a, ChatRoom b) => TestUtil.WaitFor(() => a.Members.Count > 0 && b.Members.Count > 0, 20_000);

    private static Task Verified(ChatNode at) => TestUtil.WaitFor(() => at.ConnectedPeers.Any(p => p.PostQuantumIdentity == PostQuantumIdentity.Verified), 20_000);

    [Fact]
    public async Task Signed_items_arrive_and_unsigned_ones_from_someone_whose_key_is_known_are_refused()
    {
        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        using var writer = Writer();
        var rw = await writer.JoinRoomAsync("lobby");
        await Together(rw, rb);
        await Verified(bob);

        rw.AddSound("signed", Clip());
        rw.AddGif(Png(1));
        rw.StartHostingPlaylist("server");
        rw.AddToPlaylist(Film("one"));
        writer.SetAvatar(Png(2));
        var first = await Pinnable(rw, "first");
        rw.PinMessage(first);
        await TestUtil.WaitFor(() => rb.Sounds.Count == 1 && rb.Gifs.Count == 1 && rb.Playlist.Items.Count == 1 && bob.AvatarOf(writer.AccountId) != null && rb.PinnedMessages.Count == 1, 20_000);

        writer.SignMessages = false;   // stands in for an earlier version
        rw.PinMessage(await Pinnable(rw, "second"));
        rw.AddSound("unsigned", Clip());
        rw.AddGif(Png(3));
        rw.AddToPlaylist(Film("two"));
        writer.SetAvatar(Png(4));
        // A message sent after them has arrived, so they have too.
        var got = new List<string>();
        rb.MessageReceived += m => { lock (got) got.Add(m.Text); };
        await rw.SendAsync("after");
        await TestUtil.WaitFor(() => { lock (got) return got.Contains("after"); }, 20_000);

        Assert.Equal("signed", Assert.Single(rb.Sounds).Name);
        Assert.Single(rb.Gifs);
        Assert.Single(rb.Playlist.Items);
        Assert.Equal(Png(2), bob.AvatarOf(writer.AccountId));
        Assert.Equal("first", Assert.Single(rb.PinnedMessages).Text);   // the unsigned pin was refused
    }

    private static async Task<ChatMessage> Pinnable(ChatRoom room, string text)
    {
        var id = await room.SendAsync(text);
        await TestUtil.WaitFor(() => room.GetHistory().Any(m => m.Id == id), 20_000);
        return room.GetHistory().Single(m => m.Id == id);
    }

    [Fact]
    public async Task Items_made_before_are_signed_when_their_owner_next_sends_them()
    {
        using var writer = Writer();
        writer.SignMessages = false;   // made by an earlier version
        var rw = await writer.JoinRoomAsync("lobby");
        rw.AddSound("old", Clip());
        rw.AddGif(Png(1));
        rw.StartHostingPlaylist("server");
        rw.AddToPlaylist(Film("one"));
        writer.SetAvatar(Png(2));
        rw.PinMessage(await Pinnable(rw, "old pin"));
        Assert.All(rw.SoundEntries.Values, s => Assert.Null(s.Pq));
        Assert.All(rw.PinEntries.Values, p => Assert.Null(p.Pq));

        // Their app is updated, and someone joins, learning their key before anything else.
        writer.SignMessages = true;
        using var bob = TestUtil.NewNode(_hub, "bob");
        var rb = await bob.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => rb.Sounds.Count == 1 && rb.Gifs.Count == 1 && rb.Playlist.Items.Count == 1 && bob.AvatarOf(writer.AccountId) != null && rb.PinnedMessages.Count == 1, 30_000);
        Assert.All(rw.PinEntries.Values, p => Assert.NotNull(p.Pq));
        Assert.All(rw.SoundEntries.Values, s => Assert.NotNull(s.Pq));
        Assert.All(rw.GifEntries.Values, g => Assert.NotNull(g.Pq));
        Assert.NotNull(rw.PlaylistState!.Pq);
    }

    [Fact]
    public void An_unsigned_record_is_written_as_earlier_versions_write_it()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var sound = SignedSound.Create(_writer, "room", SignedSound.NewId(), "a", "b", new string('a', 64), 100, 100, 1, deleted: false);
        var gif = SignedGif.Create(_writer, "room", SignedGif.NewId(), "b", new string('a', 64), 100, "image/png", 1, 1, 1, deleted: false);
        var list = SignedPlaylist.Create(_writer, "room", "b", "server", 1, false, Array.Empty<PlaylistItem>());
        var pin = SignedPin.Create(_writer, "room", RoomChannels.DefaultText, new string('a', 32), new string('b', 64), "a", "b", "words", 1, 1);
        foreach (var json in new[] { JsonSerializer.Serialize(sound, web), JsonSerializer.Serialize(gif, web), JsonSerializer.Serialize(list, web), JsonSerializer.Serialize(pin, web) })
            Assert.DoesNotContain("\"pq\"", json);
    }
}
