using System.Net;
using System.Net.Sockets;

namespace Yaparr.Transport;

/// <summary>
/// The ports a router will hand out next, as measured just now: a router of the strict kind (a new public port for every destination) often counts
/// up, one port at a time or by a fixed step. <see cref="Ports"/> are then the ports its next destinations will get, in the order they get them.
/// </summary>
internal sealed record PortPrediction(IPAddress Address, int Next, int Stride)
{
    /// <summary>The widest step between two ports that still counts as counting up; random routers give far larger ones.</summary>
    public const int MaxStride = 16;

    /// <summary>The ports the next <paramref name="count"/> destinations will get, nearest first.</summary>
    public IEnumerable<int> Ports(int count)
    {
        for (int i = 0; i < count; i++)
        {
            long port = Next + (long)i * Stride;
            if (port > 65535) yield break;
            yield return (int)port;
        }
    }

    public string Encode() => $"{Address}|{Next}|{Stride}";

    public static PortPrediction? Decode(string text)
    {
        var parts = text.Split('|');
        if (parts.Length != 3 || !IPAddress.TryParse(parts[0], out var address) || address.AddressFamily != AddressFamily.InterNetwork
            || !int.TryParse(parts[1], out var next) || !int.TryParse(parts[2], out var stride)) return null;
        return Valid(next, stride) ? new PortPrediction(address, next, stride) : null;
    }

    private static bool Valid(int next, int stride) => stride is >= 1 and <= MaxStride && next is >= 1024 and <= 65535;

    /// <summary>
    /// What two answers in a row say. The first and second ports are those a router gave to two new destinations, one after the other; null when they
    /// do not look like counting (the same port twice, going down, or a jump).
    /// </summary>
    public static PortPrediction? FromTwo(IPAddress address, int first, int second)
    {
        int stride = second - first;
        return Valid(second + stride, stride) ? new PortPrediction(address, second + stride, stride) : null;
    }
}

/// <summary>
/// Meeting through two strict routers (see <c>docs/relaying.md</c>): each side asks two STUN servers it has not just used (new destinations, so the
/// router gives each a new port) to see how the router counts, and the two sides then send to each other's next ports, one packet each, in the same
/// order. The i-th packet of one side leaves from the port the other side aims its i-th packet at, so the two meet if neither router handed out a
/// port to anyone else in between.
/// </summary>
internal static class PortPunch
{
    /// <summary>How many new destinations each side sends to in one try.</summary>
    public const int Targets = 24;

    /// <summary>Asks two of the <paramref name="servers"/>, one after the other, from the socket itself. Null when they do not both answer or the ports do not count up.</summary>
    public static async Task<PortPrediction?> MeasureAsync(UdpMux mux, IReadOnlyList<IPEndPoint> servers, CancellationToken ct)
    {
        using var transactions = new StunTransactions(mux) { Attempts = 2, InitialRetransmit = TimeSpan.FromMilliseconds(300) };
        IPEndPoint? previous = null;
        foreach (var server in servers)
        {
            var reply = await transactions.RequestAsync(new StunMessage(StunType.BindingRequest), server, null, ct).ConfigureAwait(false);
            if (reply is not { Type: StunType.BindingSuccess } || reply.GetMappedAddress() is not { } mapped) continue;
            if (previous != null && previous.Address.Equals(mapped.Address)) return PortPrediction.FromTwo(mapped.Address, previous.Port, mapped.Port);
            previous = mapped;
        }
        return null;
    }
}
