using System.Net;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Discovery.Dht;
using Yaparr.Transport;

namespace Yaparr.Tests;

// Voice and stream packets, DHT questions and relaying each have a limit; what is over is dropped.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class PacketLimitTests
{
    private static ChatNode Node(string name, InMemoryDiscoveryHub hub, PeerLimits? limits = null) => new(new ChatNodeOptions
    {
        DisplayName = name,
        Limits = limits ?? new PeerLimits(),
        DiscoveryFactory = mux => hub.CreateClient(new IPEndPoint(IPAddress.Loopback, mux.LocalPort)),
        DiscoveryInterval = TimeSpan.FromMilliseconds(300),
        Network = TestUtil.FastNetwork,
        MeasureUpload = false,
    });

    [Fact]
    public async Task Voice_packets_past_the_allowance_are_dropped_and_the_sender_stays_connected()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = Node("alice", hub);
        using var bob = Node("bob", hub, new PeerLimits { VoiceBurst = 10, VoicePerSecond = 0.001 });
        alice.Start(); bob.Start();
        await alice.ConnectAsync(new IPEndPoint(IPAddress.Loopback, bob.Mux.LocalPort), bob.Id).WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => bob.ConnectedPeers.Any(p => p.DisplayName == "alice"));

        var connection = alice.Network.Get(bob.Id)!;
        for (int i = 0; i < 60; i++) connection.SendUnreliable(ChannelIds.Voice, new byte[120]);

        await TestUtil.WaitFor(() => bob.VoicePacketsOverLimit >= 40);
        Assert.True(bob.VoicePacketsOverLimit <= 50);
        Assert.Contains(bob.ConnectedPeers, p => p.DisplayName == "alice");
    }

    [Fact]
    public async Task A_stream_is_cut_to_its_allowance_and_one_inside_it_loses_nothing()
    {
        var hub = new InMemoryDiscoveryHub();
        using var sharer = Node("sharer", hub);
        using var roomy = Node("roomy", hub);
        using var tight = Node("tight", hub, new PeerLimits { MediaBytesPerSecond = 10_000, MediaPacketsPerSecond = 10, MediaHeadroom = 0.001 });
        var nodes = new[] { sharer, roomy, tight };
        foreach (var node in nodes) node.Start();
        var rooms = new List<ChatRoom>();
        foreach (var node in nodes) rooms.Add(await node.JoinRoomAsync("limits"));
        await TestUtil.WaitFor(() => rooms.All(r => r.Members.Count == 2), 20_000);

        using var source = sharer.StartMedia(rooms[0], "screen", "screen", kbps: 1000);
        await TestUtil.WaitFor(() => rooms.Skip(1).All(r => r.MediaGroups.Any(m => m.Id == source.Info.Id)), 20_000);
        using var first = roomy.WatchMedia(rooms[1], source.Info.Id);
        using var second = tight.WatchMedia(rooms[2], source.Info.Id);
        await TestUtil.WaitFor(() => first.Status.Attached && second.Status.Attached, 20_000);

        for (int i = 0; i < 300; i++)
        {
            await source.SendFrameAsync(new byte[900], false);
            if (i % 20 == 19) await Task.Delay(20);
        }

        await TestUtil.WaitFor(() => tight.MediaPacketsOverLimit > 100);
        Assert.Equal(0, roomy.MediaPacketsOverLimit);
        Assert.Contains(tight.ConnectedPeers, p => p.DisplayName == "sharer");
    }

    [Fact]
    public void A_streams_allowance_follows_its_bitrate_but_has_a_floor()
    {
        var limits = new PeerLimits { MediaBytesPerSecond = 1000, MediaPacketsPerSecond = 1_000_000, MediaHeadroom = 4 };
        long now = Environment.TickCount64;
        int Taken(int kbps)
        {
            var allowance = new MediaAllowance(limits, kbps);
            int taken = 0;
            while (allowance.Admit(1000, now)) taken++;
            return taken;
        }
        Assert.Equal(2, Taken(0));          // the floor, two seconds of it
        Assert.Equal(1000, Taken(1000));    // 125,000 bytes a second, four times over, for two seconds
    }

    [Fact]
    public void One_address_that_asks_too_much_does_not_use_up_everyone_elses_allowance()
    {
        var limit = new DhtQueryLimiter(new DhtOptions { QueryBurstPerAddress = 3, QueriesPerSecondPerAddress = 1, QueryBurst = 5, QueriesPerSecond = 1 });
        long now = Environment.TickCount64;
        IPAddress noisy = IPAddress.Parse("203.0.113.1"), quiet = IPAddress.Parse("203.0.113.2"), third = IPAddress.Parse("203.0.113.3");

        Assert.Equal(3, Enumerable.Range(0, 50).Count(_ => limit.Allow(noisy, now)));
        Assert.True(limit.Allow(quiet, now));
        Assert.True(limit.Allow(third, now));
        Assert.False(limit.Allow(third, now));      // the total of five is used up
        Assert.Equal(48, limit.Dropped);
        Assert.True(limit.Allow(noisy, now + 1500));
    }

    [Fact]
    public void This_computer_is_held_only_to_the_total_and_the_list_of_addresses_stays_bounded()
    {
        var limit = new DhtQueryLimiter(new DhtOptions { QueryBurstPerAddress = 1, QueryBurst = 100_000 });
        long now = Environment.TickCount64;
        for (int i = 0; i < 20; i++) Assert.True(limit.Allow(IPAddress.Loopback, now));

        for (int i = 0; i < DhtQueryLimiter.MaxAddresses + 100; i++) limit.Allow(new IPAddress(new byte[] { 10, 0, (byte)(i >> 8), (byte)i }), now);
        Assert.Equal(DhtQueryLimiter.MaxAddresses, limit.Tracked);
        limit.Allow(IPAddress.Parse("203.0.113.9"), now + 120_000);
        Assert.Equal(1, limit.Tracked);             // the idle ones made way
    }

    [Theory]
    [InlineData(100_000, 64 * 1024, 32 * 1024)]                 // a slow line: the floor
    [InlineData(2_500_000, 500_000, 187_500)]                   // 20 Mbit/s
    [InlineData(125_000_000, 4 * 1024 * 1024, 1536 * 1024)]     // a gigabit: the ceiling
    public void Relaying_is_sized_from_the_measured_upload(long measured, int total, int perSender)
    {
        Assert.Equal((total, perSender), UploadPlan.RelayLimits(measured, 256 * 1024, 96 * 1024));
    }

    [Fact]
    public void Relay_limits_can_change_while_running()
    {
        var budget = new RelayBudget(bytesPerSecond: 1000, bytesPerSender: 1000, maxPairs: 4, nowMs: 0);
        Assert.True(budget.TryForward("a", "b", 1000, 0));
        Assert.False(budget.TryForward("a", "b", 1000, 0));
        budget.SetRates(8000, 4000);
        Assert.True(budget.TryForward("a", "b", 4000, 10_000));   // ten seconds on, a second's worth of the new rate is there
        Assert.False(budget.TryForward("a", "b", 1000, 10_000));
        Assert.True(budget.TryForward("c", "b", 4000, 10_000));
        Assert.False(budget.TryForward("d", "b", 1000, 10_000));  // and the total is the new one too
    }
}
