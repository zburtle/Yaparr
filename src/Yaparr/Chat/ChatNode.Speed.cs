using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

/// <summary>A message of the upload test between two members: a request, the go-ahead, the end of the train and the result.</summary>
internal sealed class WireSpeed
{
    /// <summary>"req" and "go" or "no" to start, "end" after the packets, "res" with what arrived.</summary>
    public string Op { get; set; } = "";
    public string Id { get; set; } = "";
    public int N { get; set; }
    public int Size { get; set; }

    /// <summary>In a result: how many packets arrived, how many bytes came after the first, and the microseconds between the first and the last.</summary>
    public int Got { get; set; }
    public long Bytes { get; set; }
    public long Us { get; set; }
}

/// <summary>What the measured upload speed of a member means for the streams it passes on.</summary>
internal static class UploadPlan
{
    public const int MinForward = 128 * 1024, MaxFanout = 6;

    /// <summary>
    /// How many members the sharer of a stream sends to directly: two fifths of its upload, as for others, but up to 8 MB/s, since the person sharing chose to and their
    /// connection is the one that was measured. The configured number of places until the upload is measured; <paramref name="mayGrow"/> lets a fast connection use
    /// more than that (up to 6).
    /// </summary>
    public static int RootFanout(long? measured, int kbps, int configured, bool mayGrow = false)
    {
        if (measured is not > 0) return configured;
        double stream = Math.Max(8, kbps) * 125.0;
        double allowance = Math.Clamp(measured.Value * 2 / 5, MinForward, 8 * 1024 * 1024);
        int fits = (int)Math.Clamp(allowance / stream, 1, MaxFanout);
        // With the number left to the default, the connection decides (1 to 6); with a number the caller chose, it can only lower it.
        return mayGrow ? fits : Math.Min(configured, fits);
    }

    /// <summary>
    /// How many times the stream's bitrate a frame is sent at (3 unless the environment variable YAPARR_FRAME_PACE says another number, from 1.2 to 10): lower
    /// spreads a key frame over more time, which a viewer on a weak Wi-Fi link may need, at the cost of a longer wait for each key frame.
    /// </summary>
    public static readonly double PaceMultiple = double.TryParse(Environment.GetEnvironmentVariable("YAPARR_FRAME_PACE"), System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out var asked) ? Math.Clamp(asked, 1.2, 10) : 3;

    /// <summary>
    /// How fast the packets of one frame are spread out, in bytes per second for each copy sent. A frame goes out at three times the stream's bitrate, so a big
    /// key frame is over in a fraction of a second; but on a line that carries less than that, the burst fills the router's queue and packets are lost (a 6 Mbit/s
    /// screen went out at 18 Mbit/s from a line measured at 7.6 Mbit/s, with thousands of packets sent again a minute). So once the upload is measured the pace
    /// stays within four fifths of it, shared by <paramref name="copies"/> (the viewers the sharer sends to directly); and never under a fifth more than the
    /// stream itself, or the frames would queue behind the pace and hold the capture back. A fast line, and a stream that is far below the line, keep the 3x pace.
    /// </summary>
    public static double FramePaceBytesPerSecond(long? measuredUpload, int kbps, int copies, double? multiple = null)
    {
        double stream = Math.Max(8, kbps) * 125.0;
        double burst = Math.Max(256 * 1024, stream * (multiple ?? PaceMultiple));
        if (measuredUpload is not > 0) return burst;
        double line = measuredUpload.Value * 0.8 / Math.Max(1, copies);
        return Math.Min(burst, Math.Max(line, stream * 1.2));
    }

    /// <summary>How much a member forwards for others: two fifths of what it can send, however much that is, and at least <see cref="MinForward"/>. The configured number until it is measured.</summary>
    public static int ForwardBytesPerSecond(long? measured, int configured) =>
        measured is > 0 ? (int)Math.Clamp(measured.Value * 2 / 5, MinForward, int.MaxValue) : configured;

    /// <summary>
    /// What it forwards for members who cannot reach each other (not streams, which have the allowance above): a fifth of a measured upload, between
    /// 64 KB/s and 4 MB/s. Any one member gets the same share of that as of the configured caps, and at least 32 KB/s.
    /// </summary>
    public static (int Total, int PerSender) RelayLimits(long measured, int configuredTotal, int configuredPerSender)
    {
        int total = (int)Math.Clamp(measured / 5, 64 * 1024, 4 * 1024 * 1024);
        long share = (long)total * configuredPerSender / Math.Max(1, configuredTotal);
        return (total, (int)Math.Clamp(share, 32 * 1024, total));
    }

    /// <summary>How many members it can pass a stream of this bitrate on to. The configured number until it is measured.</summary>
    public static int Fanout(long? measured, int kbps, int configured)
    {
        if (measured is not > 0) return configured;
        double stream = Math.Max(8, kbps) * 125.0;   // kilobits per second in bytes per second
        return (int)Math.Clamp(ForwardBytesPerSecond(measured, 0) / stream, 1, MaxFanout);
    }
}

// How much this device can really send. Streams are passed on from member to member, so how many members one can serve depends on its upload,
// which is not a thing the app can read off the machine. It uploads a few megabytes to a speed test server where one is set (WebUploadTest).
// Otherwise one member sends a short burst of packets to a peer who is far enough away to say something about the internet connection, and
// the peer reports how fast they arrived. That costs about 130 KB now and then.
public sealed partial class ChatNode
{
    private const int SpeedPackets = 120, SpeedPacketBytes = 1100, SpeedMaxPackets = 200, SpeedMinPackets = 30;
    private static readonly TimeSpan SpeedWait = TimeSpan.FromSeconds(6);

    private long _measuredUpload;
    private long _serverTestFailedAt = long.MinValue / 2;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<WireSpeed>> _speedWaits = new();
    private readonly ConcurrentDictionary<string, SpeedTrain> _speedTrains = new();
    private readonly ConcurrentDictionary<PeerId, long> _speedLastServed = new();

    private sealed class SpeedTrain
    {
        public long First, Last;
        public int Got;
        public long Bytes;
    }

    /// <summary>What this device can send to the internet, in bytes per second, as last measured; null until it has been.</summary>
    /// <summary>
    /// How many members a stream of this bitrate can be sent to directly from a connection with this upload (1 to 6), for telling the person
    /// who is about to share what their connection suits. <paramref name="measuredUpload"/> is <see cref="MeasuredUploadBytesPerSecond"/>.
    /// </summary>
    public static int DirectViewersAt(long? measuredUpload, int kbps) => UploadPlan.RootFanout(measuredUpload, kbps, 3, mayGrow: true);

    /// <summary>How many times the stream's bitrate each frame of a share is sent at (3, or what YAPARR_FRAME_PACE says), for the log.</summary>
    public static double FramePaceMultiple => UploadPlan.PaceMultiple;

    public long? MeasuredUploadBytesPerSecond => Interlocked.Read(ref _measuredUpload) is var v and > 0 ? v : null;

    /// <summary>What this device passes on for other members, in kilobytes per second: from its measured upload, or the configured amount.</summary>
    public int RelayForwardKilobytes => ForwardBytesPerSecond / 1024;

    internal int ForwardBytesPerSecond => UploadPlan.ForwardBytesPerSecond(MeasuredUploadBytesPerSecond, _options.MediaBytesPerSecond);

    private void StartSpeedProbes()
    {
        if (!_options.MeasureUpload) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_options.SpeedProbeDelay, _cts.Token).ConfigureAwait(false);
                while (!_cts.IsCancellationRequested)
                {
                    // A device that does not relay has no use for the number.
                    bool fromServer = IsRelayCapable && await MeasureOnceAsync(_cts.Token).ConfigureAwait(false);
                    var wait = MeasuredUploadBytesPerSecond == null ? _options.SpeedProbeRetry
                        : fromServer ? _options.UploadTestInterval : _options.SpeedProbeInterval;
                    await Task.Delay(wait, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _options.Log?.Invoke("upload test stopped: " + ex.Message); }
        });
    }

    /// <summary>Measures the upload once: against the speed test server, or against members when that cannot be done. True if it was the server.</summary>
    internal async Task<bool> MeasureOnceAsync(CancellationToken ct)
    {
        if (await MeasureAgainstServerAsync(ct).ConfigureAwait(false) is { } rate)
        {
            KeepMeasurement(rate, "the speed test server");
            return true;
        }
        await MeasureAgainstMembersAsync(ct).ConfigureAwait(false);
        return false;
    }

    private async Task<long?> MeasureAgainstServerAsync(CancellationToken ct)
    {
        if (_options.UploadTestUrl is not { } url) return null;
        // Our own VPN and gateway carry only our UDP: a web upload would go round them, showing the server the real address and measuring another way out.
        if (_options.Vpn != null || _tunnel != null || _gateway != null) return null;
        // It fills the line for a few seconds, which a call or a stream would feel.
        if (TakesPartInStream || _rooms.Values.Any(r => r.ActiveVoice != null)) return null;
        // One that failed is not tried again every minute while there is no member to ask either.
        long now = Environment.TickCount64;
        if (now - _serverTestFailedAt < (long)_options.SpeedProbeInterval.TotalMilliseconds) return null;

        var rate = await WebUploadTest.MeasureAsync(url, ct, _options.Log).ConfigureAwait(false);
        if (rate == null)
        {
            _serverTestFailedAt = now;
            _options.Log?.Invoke($"upload test against {url.Host} failed; asking members instead");
        }
        return rate;
    }

    // Tests the connection to a couple of peers and keeps the best result: a slow peer says little about how fast we can send.
    private async Task MeasureAgainstMembersAsync(CancellationToken ct)
    {
        var peers = _peers.Values
            .Where(p => p.Connection.State == ConnectionState.Established && !p.Connection.IsRelayed && !IsMetered(p.Connection) && !IsSibling(p)
                        && (_options.SpeedProbeLocalPeers || !IsLocalAddress(p.Connection.RemoteEndPoint.Address)))
            .OrderBy(_ => Random.Shared.Next()).Take(2).ToList();
        long best = 0;
        foreach (var peer in peers)
        {
            if (await MeasureUploadAsync(peer.Id, ct).ConfigureAwait(false) is { } rate) best = Math.Max(best, rate);
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        if (best > 0) KeepMeasurement(best, "members");
    }

    private void KeepMeasurement(long rate, string against)
    {
        long previous = Interlocked.Read(ref _measuredUpload);
        long blended = previous > 0 ? (previous + rate) / 2 : rate;
        Interlocked.Exchange(ref _measuredUpload, blended);
        var (relayTotal, relayPerSender) = UploadPlan.RelayLimits(blended, _options.Network.RelayBytesPerSecond, _options.Network.RelayBytesPerSender);
        Network.SetRelayLimits(relayTotal, relayPerSender);
        _options.Log?.Invoke($"upload speed measured against {against}: about {blended * 8 / 1_000_000.0:0.0} Mbit/s; passing on {ForwardBytesPerSecond / 1024} KB/s of streams");
    }

    private static bool IsLocalAddress(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (a.GetAddressBytes()[0] & 0xFE) == 0xFC;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    /// <summary>
    /// Sends a burst of packets to one peer and works out the speed from how closely together they arrived. Null if the peer would not take
    /// part, too few packets arrived, or it did not answer.
    /// </summary>
    internal async Task<long?> MeasureUploadAsync(PeerId peerId, CancellationToken ct)
    {
        if (!_peers.TryGetValue(peerId, out var peer) || peer.Connection.State != ConnectionState.Established || peer.Connection.IsRelayed) return null;
        var idBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8);
        string id = Convert.ToHexString(idBytes);
        var go = new TaskCompletionSource<WireSpeed>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<WireSpeed>(TaskCreationOptions.RunContinuationsAsynchronously);
        _speedWaits[id] = go;
        _speedWaits[id + "/res"] = result;
        try
        {
            Send(peer.Connection, new Wire { Type = Wire.Speed, Spd = new WireSpeed { Op = "req", Id = id, N = SpeedPackets, Size = SpeedPacketBytes } });
            if ((await go.Task.WaitAsync(SpeedWait, ct).ConfigureAwait(false)).Op != "go") return null;

            var packet = new byte[SpeedPacketBytes];
            idBytes.CopyTo(packet, 0);
            for (int i = 0; i < SpeedPackets; i++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), (uint)i);
                try { peer.Connection.SendUnreliable(ChannelIds.Speed, packet); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return null; }
            }
            Send(peer.Connection, new Wire { Type = Wire.Speed, Spd = new WireSpeed { Op = "end", Id = id, N = SpeedPackets } });

            var res = await result.Task.WaitAsync(SpeedWait, ct).ConfigureAwait(false);
            if (res.Got < SpeedMinPackets || res.Us <= 0 || res.Bytes <= 0) return null;
            // The first packet only starts the clock; the bytes that arrived after it over the time they took are the speed of the narrowest link.
            return (long)Math.Clamp(res.Bytes * 1_000_000.0 / res.Us, 16 * 1024, 200L * 1024 * 1024);
        }
        catch (TimeoutException) { return null; }
        finally
        {
            _speedWaits.TryRemove(id, out _);
            _speedWaits.TryRemove(id + "/res", out _);
        }
    }

    private void OnSpeed(PeerState peer, WireSpeed m)
    {
        if (m.Id.Length != 16) return;
        switch (m.Op)
        {
            case "req":
            {
                // From someone connected straight to us only, at most now and then, and no bigger than the test needs.
                long now = Environment.TickCount64;
                bool allowed = !peer.Connection.IsRelayed && m.N is >= SpeedMinPackets and <= SpeedMaxPackets && m.Size is >= 200 and <= PeerConnection.MaxUnreliablePayload
                               && _speedTrains.Count < 4
                               && now - _speedLastServed.GetValueOrDefault(peer.Id, long.MinValue / 2) >= (long)_options.SpeedTestMinGap.TotalMilliseconds;
                if (allowed)
                {
                    _speedLastServed[peer.Id] = now;
                    _speedTrains[m.Id] = new SpeedTrain();
                    // A train that never ends is forgotten.
                    _ = Task.Delay(30_000).ContinueWith(_ => _speedTrains.TryRemove(m.Id, out SpeedTrain? _));
                }
                Send(peer.Connection, new Wire { Type = Wire.Speed, Spd = new WireSpeed { Op = allowed ? "go" : "no", Id = m.Id } });
                break;
            }
            case "end":
                if (!_speedTrains.ContainsKey(m.Id)) break;
                // Packets can still be on their way when the end arrives.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(300).ConfigureAwait(false);
                    if (!_speedTrains.TryRemove(m.Id, out var train)) return;
                    long ticks;
                    int got;
                    long bytes;
                    lock (train) { ticks = train.Last - train.First; got = train.Got; bytes = train.Bytes; }
                    Send(peer.Connection, new Wire { Type = Wire.Speed, Spd = new WireSpeed { Op = "res", Id = m.Id, Got = got, Bytes = bytes, Us = (long)(ticks * 1_000_000.0 / Stopwatch.Frequency) } });
                });
                break;
            case "go" or "no":
                if (_speedWaits.TryGetValue(m.Id, out var go)) go.TrySetResult(m);
                break;
            case "res":
                if (_speedWaits.TryGetValue(m.Id + "/res", out var res)) res.TrySetResult(m);
                break;
        }
    }

    // A packet of a train: only the arrival time and size are kept.
    private void OnSpeedData(PeerConnection conn, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        if (reliable || data.Length < 12) return;
        if (!_speedTrains.TryGetValue(Convert.ToHexString(data.Span[..8]), out var train)) return;
        long now = Stopwatch.GetTimestamp();
        lock (train)
        {
            if (train.Got == 0) train.First = now;
            else train.Bytes += data.Length;
            train.Last = now;
            train.Got++;
        }
    }
}
