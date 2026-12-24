using System.Collections.Concurrent;
using System.Text;
using Yaparr.Chat;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>Streams whose sharer signs a list of the packets that follow in place of each packet (see MediaWire).</summary>
public class PacketListTests
{
    private static byte[] Listed(uint seq, string text) => MediaWire.PackListed(1, 2, seq, 8, Encoding.UTF8.GetBytes(text));
    private static byte[] ListFor(uint seq, PeerIdentity signer, params byte[][] packets) => MediaWire.PackList(1, 2, seq, 8, false, packets, signer);
    private static ReadOnlySpan<byte> Payload(byte[] list) => list.AsSpan(MediaWire.HeaderSize, list.Length - MediaWire.HeaderSize - MediaWire.SignatureSize);

    [Fact]
    public void A_packet_is_taken_only_as_its_list_says_it_is()
    {
        using var sharer = PeerIdentity.Generate();
        var lists = new PacketLists();
        byte[] one = Listed(11, "one"), two = Listed(12, "two");
        var list = ListFor(10, sharer, one, two);

        // Before the list, a packet waits; one that is not what the list then says is thrown away.
        Assert.Equal(PacketLists.Verdict.Held, lists.Offer(11, one, 0));
        Assert.Equal(PacketLists.Verdict.Held, lists.Offer(12, Listed(12, "TWO"), 0));
        Assert.Equal(new[] { one }, lists.Take(10, Payload(list), 10));
        Assert.Equal(0, lists.Waiting);

        // After it, each is judged at once.
        Assert.Equal(PacketLists.Verdict.Good, lists.Offer(12, two, 20));
        Assert.Equal(PacketLists.Verdict.Bad, lists.Offer(12, Listed(12, "TWO"), 20));
        Assert.Equal(PacketLists.Verdict.Bad, lists.Offer(11, Listed(11, "two"), 20));
        Assert.Equal(PacketLists.Verdict.Held, lists.Offer(13, Listed(13, "not listed"), 20));

        // What is changed on the way (the hop count, the replay mark) is not part of what is vouched for.
        var passedOn = (byte[])two.Clone();
        passedOn[17] = 3;
        passedOn[0] |= MediaWire.ReplayFlag;
        Assert.Equal(PacketLists.Verdict.Good, lists.Offer(12, passedOn, 20));
    }

    [Fact]
    public void What_waits_for_a_list_is_bounded_and_a_list_that_is_cut_short_says_nothing()
    {
        using var sharer = PeerIdentity.Generate();
        var lists = new PacketLists();
        for (uint seq = 0; seq < 2000; seq++) lists.Offer(seq, Listed(seq, "x"), seq);
        Assert.True(lists.Waiting <= 512);
        var list = ListFor(5000, sharer, Listed(5001, "a"), Listed(5002, "b"));
        Assert.Empty(lists.Take(5000, Payload(list)[..^1], 6000));
        Assert.Equal(PacketLists.Verdict.Held, lists.Offer(5001, Listed(5001, "a"), 6000));
    }

    [Fact]
    public void A_version_from_before_cannot_check_the_announcement_of_a_stream_with_lists()
    {
        using var sharer = PeerIdentity.Generate();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ann = SignedMedia.Create(sharer, "room", "screen", "0123456789abcdef", "s", now, true, 2, signed: true, upstream: false, 1000, lists: true);
        Assert.True(ann.Lists);
        Assert.True(SignedMedia.Verify(ann, "room"));
        // It reads the announcement without the word it does not know, and the signature does not fit what it then has.
        Assert.False(SignedMedia.Verify(ann with { Lists = null }, "room"));
        // A stream that is not signed, or goes both ways, has no lists, and earlier versions take it up as before.
        Assert.Null(SignedMedia.Create(sharer, "room", "voice", "0123456789abcdef", "v", now, true, 2, signed: false, upstream: true, 64, lists: true).Lists);
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class ListedStreamTests
{
    private static byte[] Frame(int n, int size) => Enumerable.Range(0, size).Select(i => (byte)(n * 31 + i * 7)).ToArray();

    private static ConcurrentDictionary<uint, byte[]> Frames(MediaView view)
    {
        var got = new ConcurrentDictionary<uint, byte[]>();
        uint n = 0;
        view.FrameReceived += f => got[++n] = f.Data.ToArray();
        return got;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // a sharer from before lists: every packet signed, and a viewer of this version still watches
    public async Task Frames_come_whole_to_every_viewer_down_a_chain(bool lists)
    {
        using var c = await MediaTreeTests.Cluster.StartAsync(4, fanout: 1, rootFanout: 1);
        c.Root.ListedStreams = lists;
        using var source = c.Root.StartMedia(c.Rooms[0], "screen", "screen", kbps: 4000);
        var views = await c.WatchAllAsync(source.Info.Id);
        try
        {
            var got = views.Select(Frames).ToList();
            var sizes = new[] { 200_000, 3000, 500, 60_000, 12_000 };   // several lists, a few packets, one packet
            for (int i = 0; i < sizes.Length; i++) { await source.SendFrameAsync(Frame(i, sizes[i]), isKey: i == 0); await Task.Delay(30); }
            await TestUtil.WaitFor(() => got.All(g => g.Count == sizes.Length), 20_000);
            Assert.All(got, g => { for (int i = 0; i < sizes.Length; i++) Assert.Equal(Frame(i, sizes[i]), g[(uint)i + 1]); });
            var kept = c.Rooms[0].Media[source.Info.Id].Recent.Values;
            Assert.Equal(lists, kept.Any(p => MediaWire.IsList(p)));
            Assert.Equal(lists, kept.Any(p => MediaWire.IsListed(p)));
        }
        finally { foreach (var v in views) v.Dispose(); }
    }

    [Fact]
    public async Task Lost_packets_and_lost_lists_are_asked_for_again()
    {
        using var c = await MediaTreeTests.Cluster.StartAsync(3, fanout: 1, rootFanout: 1);
        using var source = c.Root.StartMedia(c.Rooms[0], "screen", "screen", kbps: 4000);
        var views = await c.WatchAllAsync(source.Info.Id);
        try
        {
            var got = views.Select(Frames).ToList();
            await source.SendFrameAsync(Frame(0, 20_000), isKey: true);
            await TestUtil.WaitFor(() => got.All(g => g.Count == 1), 20_000);
            var drop = new Random(5);
            int viewerPort = c.Nodes[1].LocalPort;
            c.Root.Mux.OutboundFilter = (_, to) => to.Port != viewerPort || drop.NextDouble() > 0.08;
            // Two packets and their list to a frame, so that a good many of what is lost are lists.
            for (int n = 1; n <= 120; n++) { await source.SendFrameAsync(Frame(n, 1800), isKey: n % 20 == 0); await Task.Delay(20); }
            c.Root.Mux.OutboundFilter = null;
            await source.SendFrameAsync(Frame(200, 20_000), isKey: true);
            await TestUtil.WaitFor(() => got.All(g => g.Values.Any(f => f.SequenceEqual(Frame(200, 20_000)))), 20_000);

            var s = views[0].Status;
            Assert.True(s.RepairedAfterAsking > 0, "lost packets should have been asked for and come");
            // Most frames make it through: the repairs work with lists as they did without.
            Assert.True(got[1].Count >= 90, $"{got[1].Count} of 122 frames at the far end");
        }
        finally { foreach (var v in views) v.Dispose(); }
    }

    [Fact]
    public async Task A_member_passing_the_stream_on_cannot_put_its_own_packets_in_a_listed_stream()
    {
        using var c = await MediaTreeTests.Cluster.StartAsync(3, fanout: 1, rootFanout: 1);
        using var source = c.Root.StartMedia(c.Rooms[0], "screen", "screen", kbps: 4000);
        var views = await c.WatchAllAsync(source.Info.Id);
        try
        {
            int middle = views.FindIndex(v => v.Status.Children.Count > 0);
            int child = 1 - middle;
            var got = Frames(views[child]);
            var tag = MediaWire.TagOf(source.Info.Id);
            var origin = MediaWire.Origin8(c.Root.Id);
            using var other = PeerIdentity.Generate();
            var link = c.Nodes[middle + 1].Network.Get(c.Nodes[child + 1].Id)!;

            // Packets under the numbers the sharer is about to use, and a list for them signed with a key that is not the sharer's.
            var payload = Fragments.Pack(1, 0, 2, true, new byte[900]);
            var fakes = Enumerable.Range(2, 6).Select(s => MediaWire.PackListed(tag, origin, (uint)s, 8, payload)).ToArray();
            link.SendUnreliable(ChannelIds.Media, MediaWire.PackList(tag, origin, 1, 8, true, fakes, other));
            foreach (var fake in fakes) link.SendUnreliable(ChannelIds.Media, fake);
            await Task.Delay(300);

            for (int n = 0; n < 5; n++) { await source.SendFrameAsync(Frame(n, 3000), isKey: n == 0); await Task.Delay(30); }
            await TestUtil.WaitFor(() => got.Count == 5, 20_000);
            for (int n = 0; n < 5; n++) Assert.Equal(Frame(n, 3000), got[(uint)n + 1]);
        }
        finally { foreach (var v in views) v.Dispose(); }
    }
}
