using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

/// <summary>The spare path through a member that a small group keeps beside a direct connection (issue #82).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class DirectStandbyTests
{
    // a and b reach each other directly, with a third member who reaches both; the one of a and b with the lower id opens the spare.
    private static async Task<(ChatNode A, ChatNode B, ChatNode Member, ChatRoom Ra, ChatRoom Rb)> ThreeAsync(InMemoryDiscoveryHub hub)
    {
        var member = TestUtil.NewNode(hub, "member");
        var a = TestUtil.NewNode(hub, "a");
        var b = TestUtil.NewNode(hub, "b");
        await member.JoinRoomAsync("trio");
        var ra = await a.JoinRoomAsync("trio");
        var rb = await b.JoinRoomAsync("trio");
        await TestUtil.WaitFor(() => a.Network.Get(b.Id) is { IsRelayed: false } && b.Network.Get(a.Id) is { IsRelayed: false }, 20_000);
        await TestUtil.WaitFor(() => a.Network.HasStandby(b.Id) && b.Network.HasStandby(a.Id), 60_000);
        return (a, b, member, ra, rb);
    }

    [Fact]
    public async Task A_direct_connection_that_is_lost_goes_on_through_a_member_and_comes_back_when_it_can()
    {
        var (a, b, member, ra, rb) = await ThreeAsync(new InMemoryDiscoveryHub());
        using var _ = member; using var __ = a; using var ___ = b;
        Assert.False(a.Network.Get(b.Id)!.IsRelayed, "the spare does not replace the direct connection");

        int lost = 0;
        a.PeerDisconnected += p => { if (p.Id == b.Id) Interlocked.Increment(ref lost); };
        b.PeerDisconnected += p => { if (p.Id == a.Id) Interlocked.Increment(ref lost); };

        // The path between the two stops carrying anything; both still reach the member.
        bool blocked = true;
        a.Mux.OutboundFilter = (_, to) => !blocked || to.Port != b.LocalPort;
        b.Mux.OutboundFilter = (_, to) => !blocked || to.Port != a.LocalPort;

        await TestUtil.WaitFor(() => a.Network.Get(b.Id) is { } x && x.RelayedVia == member.Id
            && b.Network.Get(a.Id) is { } y && y.RelayedVia == member.Id, 30_000);
        var got = new TaskCompletionSource();
        rb.MessageReceived += m => { if (m.Text == "still here") got.TrySetResult(); };
        await ra.SendAsync("still here");
        await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, lost);

        blocked = false;
        await TestUtil.WaitFor(() => a.Network.Get(b.Id) is { IsRelayed: false } && b.Network.Get(a.Id) is { IsRelayed: false }, 90_000);
        Assert.Equal(0, lost);
    }

    [Fact]
    public async Task A_connection_ended_on_purpose_is_not_taken_over_by_its_spare()
    {
        var (a, b, member, _, _) = await ThreeAsync(new InMemoryDiscoveryHub());
        using var x = member; using var y = a; using var z = b;
        var direct = a.Network.Get(b.Id)!;
        int promoted = 0;
        a.Network.ConnectionPromoted += (_, _) => Interlocked.Increment(ref promoted);

        direct.Close(notifyPeer: true);

        Assert.False(a.Network.HasStandby(b.Id));
        Assert.Equal(0, promoted);
    }

    [Fact]
    public async Task A_person_who_leaves_is_gone_at_once_although_there_was_a_spare()
    {
        var (a, b, member, _, _) = await ThreeAsync(new InMemoryDiscoveryHub());
        using var x = member; using var y = a;
        var gone = new TaskCompletionSource();
        a.PeerDisconnected += p => { if (p.Id == b.Id) gone.TrySetResult(); };

        b.Dispose();

        await gone.Task.WaitAsync(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task A_server_address_from_someones_record_is_not_dialled_when_they_are_already_connected()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "a");
        using var b = TestUtil.NewNode(hub, "b");
        await a.JoinRoomAsync("pair");
        await b.JoinRoomAsync("pair");
        await TestUtil.WaitFor(() => a.Network.Get(b.Id) != null);
        var onServer = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 50000);
        a.SharedServerAddressOverride = ep => ep.Equals(onServer);
        Assert.False(a.IsRedundantServerPath(onServer, null));   // never reached, and nobody has named it

        a.NoteListed(b.Id, new[] { onServer });

        Assert.True(a.IsRedundantServerPath(onServer, null));
    }
}
