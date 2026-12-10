using System.Diagnostics;
using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

// How much a member can send decides how many others it passes a stream on to.
[Collection("real-time audio")]
[Trait(TestTraits.Run, TestTraits.Alone)]
[Trait(TestTraits.Category, TestTraits.Integration)]
public class UploadSpeedTests
{
    [Fact]
    public void Nothing_changes_until_the_upload_has_been_measured_and_then_a_slow_line_serves_fewer_members()
    {
        // Not measured: the configured numbers.
        Assert.Equal(384 * 1024, UploadPlan.ForwardBytesPerSecond(null, 384 * 1024));
        Assert.Equal(3, UploadPlan.Fanout(null, 1000, 3));

        // 2 Mbit/s up (250 KB/s): a screen at 1 Mbit/s fits once; voice, at 64 kbit/s, many times (capped).
        Assert.Equal(128 * 1024, UploadPlan.ForwardBytesPerSecond(250 * 1024, 384 * 1024));
        Assert.Equal(1, UploadPlan.Fanout(250 * 1024, 1000, 3));
        Assert.Equal(UploadPlan.MaxFanout, UploadPlan.Fanout(250 * 1024, 64, 3));

        // 40 Mbit/s up (5 MB/s): two fifths of it, so a screen can go to several members. A faster line gives more, with no ceiling.
        Assert.Equal(2 * 1024 * 1024, UploadPlan.ForwardBytesPerSecond(5 * 1024 * 1024, 384 * 1024));
        Assert.Equal(20_000_000, UploadPlan.ForwardBytesPerSecond(50_000_000, 384 * 1024));
        Assert.Equal(UploadPlan.MaxFanout, UploadPlan.Fanout(5 * 1024 * 1024, 1000, 3));

        // 8 Mbit/s up (1 MB/s) serves a screen to three.
        Assert.Equal(3, UploadPlan.Fanout(1024 * 1024, 1000, 3));
    }

    [Fact]
    public void The_multiple_of_the_stream_a_frame_goes_out_at_can_be_chosen_and_follows_the_bitrate()
    {
        Assert.Equal(2700 * 125.0 * 1.5, UploadPlan.FramePaceBytesPerSecond(null, 2700, 1, 1.5));
        Assert.Equal(2700 * 125.0 * 3, UploadPlan.FramePaceBytesPerSecond(null, 2700, 1, 3));
        // Never under a fifth more than the stream, whatever the multiple (1.2 is the lowest that can be asked for).
        Assert.Equal(6000 * 125.0 * 1.2, UploadPlan.FramePaceBytesPerSecond(null, 6000, 1, 1.2), 3);
    }

    [Fact]
    public void A_frame_is_spread_out_no_faster_than_the_line_can_take_it()
    {
        const double MbitInBytes = 125_000;

        // Not measured: three times the stream, as before (at least 256 KB/s).
        Assert.Equal(6000 * 125.0 * 3, UploadPlan.FramePaceBytesPerSecond(null, 6000, 1));
        Assert.Equal(256 * 1024, UploadPlan.FramePaceBytesPerSecond(null, 64, 1));

        // A friend's 6 Mbit/s screen on a line measured at 7.6 Mbit/s went out at 18 Mbit/s and lost packets by the thousand. Now the burst stays
        // under the line (and over the stream, so frames still keep up): 7.2 Mbit/s, not 18.
        double pace = UploadPlan.FramePaceBytesPerSecond((long)(7.6 * MbitInBytes), 6000, 1);
        Assert.InRange(pace, 6000 * 125.0 * 1.2 - 1, 7.6 * MbitInBytes);

        // A 2 Mbit/s screen on a 8.9 Mbit/s line was healthy at 6 Mbit/s: unchanged.
        Assert.Equal(2000 * 125.0 * 3, UploadPlan.FramePaceBytesPerSecond((long)(8.9 * MbitInBytes), 2000, 1));

        // A fast line keeps the full pace.
        Assert.Equal(6000 * 125.0 * 3, UploadPlan.FramePaceBytesPerSecond(25_000_000, 6000, 1));

        // Several viewers sent to directly share the line: each copy goes slower.
        double one = UploadPlan.FramePaceBytesPerSecond(500_000, 1000, 1), three = UploadPlan.FramePaceBytesPerSecond(500_000, 1000, 3);
        Assert.True(three < one);
        // But never under a fifth more than the stream itself.
        Assert.True(three >= 1000 * 125.0 * 1.2 - 1);
    }

    [Fact]
    public void The_sharer_sends_to_as_many_members_as_its_own_upload_carries()
    {
        // Not measured: the places it was started with.
        Assert.Equal(3, UploadPlan.RootFanout(null, 4000, 3));
        // 10 Mbit/s up (1.25 MB/s): two fifths is 0.5 MB/s, one copy of a 4 Mbit/s screen (0.5 MB/s), not three.
        Assert.Equal(1, UploadPlan.RootFanout(1_250_000, 4000, 3));
        // The same line carries a 1 Mbit/s screen to three.
        Assert.Equal(3, UploadPlan.RootFanout(1_250_000, 1000, 3));
        // A very fast line (25 MB/s) sends 1080p at 6 Mbit/s to three.
        Assert.Equal(3, UploadPlan.RootFanout(25_000_000, 6000, 3));
        // Never more than it was started with, and the dialog asks the same question.
        Assert.Equal(2, UploadPlan.RootFanout(25_000_000, 6000, 2));
        Assert.Equal(6, ChatNode.DirectViewersAt(25_000_000, 4000));   // a fast line uses more places than the default three
        Assert.Equal(3, UploadPlan.RootFanout(25_000_000, 4000, 3));      // unless the number was chosen by the caller
        Assert.Equal(6, UploadPlan.RootFanout(25_000_000, 4000, 3, mayGrow: true));
        Assert.Equal(1, UploadPlan.RootFanout(1_250_000, 4000, 3, mayGrow: true));
        Assert.Equal(1, ChatNode.DirectViewersAt(1_250_000, 4000));
    }

    [Fact]
    public async Task A_burst_of_packets_to_a_peer_measures_the_speed_of_the_narrowest_link_and_a_second_test_is_refused()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice");
        using var b = TestUtil.NewNode(hub, "bob");
        var ra = await a.JoinRoomAsync("speed");
        var rb = await b.JoinRoomAsync("speed");
        await TestUtil.WaitFor(() => ra.MemberStates.Count == 1 && rb.MemberStates.Count == 1, 30_000);

        // Alice's line carries 400 KB/s (about 3 Mbit/s): her packets leave no faster than that.
        const double line = 400 * 1024;
        var clock = Stopwatch.StartNew();
        double startedAt = -1; long sentBytes = 0;
        a.Mux.OutboundFilter = (packet, _) =>
        {
            if (packet.Length < 1000) return true;
            // Each packet leaves when the bytes before it have had time to go, however late the one before was.
            if (startedAt < 0) startedAt = clock.Elapsed.TotalSeconds;
            double due = startedAt + sentBytes / line;
            if (clock.Elapsed.TotalSeconds < due) SpinWait.SpinUntil(() => clock.Elapsed.TotalSeconds >= due);
            sentBytes += packet.Length;
            return true;
        };

        var rate = await a.MeasureUploadAsync(b.Id, CancellationToken.None);

        Assert.NotNull(rate);
        Assert.InRange(rate!.Value, (long)(line * 0.6), (long)(line * 1.3));

        // Bob does not take part in another test so soon after.
        Assert.Null(await a.MeasureUploadAsync(b.Id, CancellationToken.None));
    }

    [Fact]
    public async Task The_speed_test_server_is_measured_against_when_it_answers()
    {
        using var server = new SpeedServer(status: 200);
        using var a = TestUtil.NewNode(new InMemoryDiscoveryHub(), "alice", uploadTestUrl: server.Url);

        // No member anywhere, and there is still a number.
        Assert.True(await a.MeasureOnceAsync(CancellationToken.None));
        Assert.NotNull(a.MeasuredUploadBytesPerSecond);
        Assert.True(server.Received >= WebUploadTest.FirstBytes, $"only {server.Received} bytes were sent");
    }

    [Fact]
    public async Task Members_are_asked_when_the_speed_test_server_refuses()
    {
        using var server = new SpeedServer(status: 429);
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "alice", uploadTestUrl: server.Url);
        using var b = TestUtil.NewNode(hub, "bob");
        var ra = await a.JoinRoomAsync("speed");
        var rb = await b.JoinRoomAsync("speed");
        await TestUtil.WaitFor(() => ra.MemberStates.Count == 1 && rb.MemberStates.Count == 1, 30_000);

        Assert.False(await a.MeasureOnceAsync(CancellationToken.None));
        Assert.NotNull(a.MeasuredUploadBytesPerSecond);
        Assert.Equal(1, server.Requests);

        // A server that has just failed is left alone for a while.
        Assert.False(await a.MeasureOnceAsync(CancellationToken.None));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task A_speed_test_server_that_is_not_there_gives_no_number()
    {
        Assert.Null(await WebUploadTest.MeasureAsync(new Uri($"http://localhost:{FreePort()}/"), CancellationToken.None));
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    // A speed test server on this machine: takes what is posted to it and answers with the given status.
    [Fact]
    public async Task An_upload_that_is_never_answered_is_tried_again()
    {
        using var server = new SpeedServer(status: 200, unanswered: 1);
        var log = new List<string>();
        Assert.NotNull(await WebUploadTest.MeasureAsync(server.Url, CancellationToken.None, log.Add, TimeSpan.FromSeconds(3)));
        Assert.Contains("no answer", Assert.Single(log));
    }

    [Fact]
    public async Task When_only_the_first_upload_gets_through_its_speed_is_used()
    {
        // Each try is two empty requests, a first upload and, on a fast line like this one, a bigger one: the bigger ones are lost.
        using var server = new SpeedServer(status: 200, unanswered: new[] { 2, 4 });
        var log = new List<string>();
        Assert.NotNull(await WebUploadTest.MeasureAsync(server.Url, CancellationToken.None, log.Add, TimeSpan.FromSeconds(3)));
        Assert.Equal(2, log.Count);
    }

    private sealed class SpeedServer : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        private int _requests;
        private long _received;

        /// <param name="unanswered">Which uploads (counting only those with something in them, from 1) are taken and never answered.</param>
        public SpeedServer(int status, params int[] unanswered)
        {
            Url = new Uri($"http://localhost:{FreePort()}/");
            _listener.Prefixes.Add(Url.ToString());
            _listener.Start();
            _ = Task.Run(async () =>
            {
                int uploads = 0;
                try
                {
                    while (true)
                    {
                        var context = await _listener.GetContextAsync();
                        Interlocked.Increment(ref _requests);
                        var body = new MemoryStream();
                        await context.Request.InputStream.CopyToAsync(body);
                        Interlocked.Add(ref _received, body.Length);
                        if (body.Length > 0 && unanswered.Contains(++uploads)) continue;
                        context.Response.StatusCode = status;
                        context.Response.Close();
                    }
                }
                catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
            });
        }

        public Uri Url { get; }
        public int Requests => Volatile.Read(ref _requests);
        public long Received => Interlocked.Read(ref _received);
        public void Dispose() => _listener.Close();
    }
}
