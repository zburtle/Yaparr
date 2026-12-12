using System.Net;
using Yaparr.Chat;

namespace Yaparr.Discovery.Dht;

/// <summary>
/// Which questions from other DHT nodes are answered. Anyone can send one, each costs work (a <c>put</c> a signature check) and an answer is bigger than
/// the question, so each address has an allowance and all of them together another. The clock is passed in.
/// </summary>
internal sealed class DhtQueryLimiter
{
    /// <summary>How many addresses are followed one by one; beyond that only the total holds.</summary>
    internal const int MaxAddresses = 4096;
    private const long IdleMs = 60_000, SweepGapMs = 5_000;

    private readonly double _rate, _burst;
    private readonly TokenBucket _all;
    private readonly Dictionary<IPAddress, (TokenBucket Bucket, long Seen)> _addresses = new();
    private readonly object _gate = new();
    private long _sweptAt = long.MinValue / 2;
    private long _dropped;

    public DhtQueryLimiter(DhtOptions options)
    {
        _rate = options.QueriesPerSecondPerAddress;
        _burst = options.QueryBurstPerAddress;
        _all = new TokenBucket(options.QueryBurst, options.QueriesPerSecond);
    }

    public long Dropped => Interlocked.Read(ref _dropped);

    internal int Tracked { get { lock (_gate) return _addresses.Count; } }

    public bool Allow(IPAddress from, long now)
    {
        // The address first, so that one that asks too much does not use up what is everyone's.
        bool allowed = (IPAddress.IsLoopback(from) || Of(from, now) is not { } own || own.TryTake(1, now)) && _all.TryTake(1, now);
        if (!allowed) Interlocked.Increment(ref _dropped);
        return allowed;
    }

    private TokenBucket? Of(IPAddress from, long now)
    {
        lock (_gate)
        {
            if (_addresses.TryGetValue(from, out var known))
            {
                _addresses[from] = (known.Bucket, now);
                return known.Bucket;
            }
            if (_addresses.Count >= MaxAddresses)
            {
                if (now - _sweptAt < SweepGapMs) return null;
                _sweptAt = now;
                foreach (var idle in _addresses.Where(kv => now - kv.Value.Seen > IdleMs).Select(kv => kv.Key).ToList()) _addresses.Remove(idle);
                if (_addresses.Count >= MaxAddresses) return null;
            }
            var bucket = new TokenBucket(_burst, _rate);
            _addresses[from] = (bucket, now);
            return bucket;
        }
    }
}
