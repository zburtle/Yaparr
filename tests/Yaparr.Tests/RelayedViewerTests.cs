using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class RelayedViewerTests
{
    // The viewer and the sharer reach each other only through a member that is not watching. A full video packet used to be too big to be
    // wrapped for that member and was thrown away before it was sent, so the viewer waited for the first picture for good.
    [Fact]
    public async Task A_viewer_reached_through_a_member_gets_pictures()
    {
        var hub = new InMemoryDiscoveryHub();
        using var sharer = TestUtil.NewNode(hub, "sharer", media: MediaOptions.Fast(3, 3));
        using var member = TestUtil.NewNode(hub, "member", media: MediaOptions.Fast(3, 3));
        using var viewer = TestUtil.NewNode(hub, "viewer", media: MediaOptions.Fast(3, 3));
        sharer.Mux.OutboundFilter = (_, to) => to.Port != viewer.LocalPort;
        viewer.Mux.OutboundFilter = (_, to) => to.Port != sharer.LocalPort;
        var rs = await sharer.JoinRoomAsync("mesh");
        await member.JoinRoomAsync("mesh");
        var rv = await viewer.JoinRoomAsync("mesh");
        await TestUtil.WaitFor(() => sharer.Network.Get(viewer.Id) is { IsRelayed: true } && viewer.Network.Get(sharer.Id) is { IsRelayed: true }, 30_000);

        // Nothing is relayed as a stream until there is one.
        Assert.False(member.IsSharingWith(sharer.Id, viewer.Id));
        // Far more than the member relays for one person otherwise (about 750 kbit/s).
        var source = sharer.StartMedia(rs, "screen", "screen", kbps: 2000);
        await TestUtil.WaitFor(() => rv.MediaGroups.Any(g => g.Id == source.Info.Id), 20_000);
        using var view = viewer.WatchMedia(rv, source.Info.Id);
        int frames = 0;
        view.FrameReceived += _ => Interlocked.Increment(ref frames);
        await TestUtil.WaitFor(() => view.Status.Attached, 20_000);

        // Five seconds of frames of 12 KB, twenty a second, a key every second and a half.
        const int sent = 100;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < sent; i++)
        {
            await source.SendFrameAsync(new byte[12_000], i % 30 == 0);
            var ahead = TimeSpan.FromMilliseconds(50 * (i + 1)) - watch.Elapsed;
            if (ahead > TimeSpan.Zero) await Task.Delay(ahead);
        }
        await TestUtil.WaitFor(() => Volatile.Read(ref frames) >= sent * 3 / 4, 10_000);

        // Only the sharer's direction, and only while the share lasts.
        Assert.True(member.IsSharingWith(sharer.Id, viewer.Id));
        Assert.False(member.IsSharingWith(viewer.Id, sharer.Id));
        source.Dispose();
        await TestUtil.WaitFor(() => !member.IsSharingWith(sharer.Id, viewer.Id), 10_000);
    }

    // The same, but the member in the middle is watching too: the viewer takes the stream from it, over their own connection,
    // and not from the sharer through it, where only as much as a member relays would arrive.
    [Fact]
    public async Task A_viewer_takes_the_stream_from_the_member_that_relays_for_it_when_that_member_watches()
    {
        var hub = new InMemoryDiscoveryHub();
        using var sharer = TestUtil.NewNode(hub, "sharer", media: MediaOptions.Fast(3, 3));
        using var member = TestUtil.NewNode(hub, "member", media: MediaOptions.Fast(3, 3));
        using var viewer = TestUtil.NewNode(hub, "viewer", media: MediaOptions.Fast(3, 3));
        sharer.Mux.OutboundFilter = (_, to) => to.Port != viewer.LocalPort;
        viewer.Mux.OutboundFilter = (_, to) => to.Port != sharer.LocalPort;
        var rs = await sharer.JoinRoomAsync("mesh");
        var rm = await member.JoinRoomAsync("mesh");
        var rv = await viewer.JoinRoomAsync("mesh");
        await TestUtil.WaitFor(() => sharer.Network.Get(viewer.Id) is { IsRelayed: true } && viewer.Network.Get(sharer.Id) is { IsRelayed: true }, 30_000);

        using var source = sharer.StartMedia(rs, "screen", "screen", kbps: 3000);
        await TestUtil.WaitFor(() => rm.MediaGroups.Any(g => g.Id == source.Info.Id) && rv.MediaGroups.Any(g => g.Id == source.Info.Id), 20_000);
        using var first = member.WatchMedia(rm, source.Info.Id);
        await TestUtil.WaitFor(() => first.Status.Attached, 20_000);
        using var view = viewer.WatchMedia(rv, source.Info.Id);
        await TestUtil.WaitFor(() => view.Status.Attached, 20_000);

        Assert.Equal(member.Id, view.Status.Parent);
    }
}
