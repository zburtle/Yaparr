using System.Buffers.Binary;
using Yaparr.Identity;
using Yaparr.Transport;

/// <summary>
/// How far another node's clock is from this one's, from pings timed there and back (as NTP does), so that a frame's delay is not measured
/// across two clocks that disagree by tens of milliseconds. The sample with the shortest round trip is used: it spent the least time waiting
/// anywhere. What is left of the error is half the difference between the way there and the way back, so never more than half that round trip.
/// The pings are the test's own, on a channel the apps do not use.
/// </summary>
public sealed class ClockSync
{
    public const byte Channel = 200;
    private const byte Ping = 1, Pong = 2;
    private const int PingBytes = 9, PongBytes = 25;

    private readonly PeerNetwork _network;
    private readonly Func<long> _now;
    private readonly object _gate = new();
    private PeerId? _asked;
    private long _bestRoundTrip = -1;
    private double _bestOffset;

    /// <summary>Answers pings from others, and lets this node ask. <paramref name="now"/> is this node's clock in milliseconds.</summary>
    public ClockSync(PeerNetwork network, Func<long>? now = null)
    {
        _network = network;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        network.RegisterChannel(Channel, OnData);
    }

    /// <summary>The other clock less this one, and the round trip of the ping that said so; null until a ping has come back.</summary>
    public (double OffsetMs, long RoundTripMs)? Best
    {
        get { lock (_gate) return _bestRoundTrip < 0 ? null : (_bestOffset, _bestRoundTrip); }
    }

    /// <summary>Sends one ping. Does nothing while there is no connection to <paramref name="peer"/>.</summary>
    public void Ask(PeerId peer)
    {
        lock (_gate) _asked = peer;
        var ping = new byte[PingBytes];
        ping[0] = Ping;
        BinaryPrimitives.WriteInt64BigEndian(ping.AsSpan(1), _now());
        if (_network.Get(peer) is { } connection) Send(connection, ping);
    }

    /// <summary>One exchange: sent and back by this node's clock, arrived and answered by the other's.</summary>
    public void Add(long sent, long arrived, long answered, long back)
    {
        long roundTrip = (back - sent) - (answered - arrived);
        if (roundTrip < 0) return;   // a clock was set while the ping was out
        lock (_gate)
        {
            if (_bestRoundTrip >= 0 && roundTrip >= _bestRoundTrip) return;
            _bestRoundTrip = roundTrip;
            _bestOffset = ((arrived - sent) + (answered - back)) / 2.0;
        }
    }

    private void OnData(PeerConnection from, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        long arrived = _now();
        var span = data.Span;
        if (span.Length == PingBytes && span[0] == Ping)
        {
            var pong = new byte[PongBytes];
            pong[0] = Pong;
            span[1..].CopyTo(pong.AsSpan(1));
            BinaryPrimitives.WriteInt64BigEndian(pong.AsSpan(9), arrived);
            BinaryPrimitives.WriteInt64BigEndian(pong.AsSpan(17), _now());
            Send(from, pong);
        }
        else if (span.Length == PongBytes && span[0] == Pong)
        {
            lock (_gate) if (from.RemoteId != _asked) return;
            Add(BinaryPrimitives.ReadInt64BigEndian(span[1..]), BinaryPrimitives.ReadInt64BigEndian(span[9..]),
                BinaryPrimitives.ReadInt64BigEndian(span[17..]), arrived);
        }
    }

    private static void Send(PeerConnection connection, byte[] message)
    {
        try { connection.SendUnreliable(Channel, message); }
        catch (InvalidOperationException) { }   // not open yet, or just closed
    }
}
