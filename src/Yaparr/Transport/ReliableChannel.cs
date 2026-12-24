namespace Yaparr.Transport;

internal sealed class ReliableChannel
{
    public const int MaxSegment = 1000;
    private const int DefaultWindow = 64;
    private const int MaxQueuedSegments = 8192;
    private const int MaxReorder = 1024;

    /// <summary>
    /// The most a single message may hold while it is being put together, and the most that waits out of order. Anyone can
    /// open a connection, so what a peer is allowed to make us hold has to be bounded here.
    /// </summary>
    internal const int MaxMessageBytes = 4 * 1024 * 1024;
    private const int MaxReorderBytes = 1024 * 1024;
    private const long BaseRtoMs = 300;
    private const long MaxRtoMs = 3000;

    // Before the first confirmation nothing says how far away the other end is. The oldest few are then sent again after BaseRtoMs and the rest wait for this, so that
    // a far one (300 ms and more there and back) is not sent everything twice.
    private const long UnknownRtoMs = 1000;
    private const int ProbesWhenUnknown = 4;

    /// <summary>A segment is taken for lost once one this many later has been confirmed: they may arrive a little out of order.</summary>
    private const int LostAfter = 3;

    /// <summary>In the middle of a message, one confirmation is sent for this many segments.</summary>
    private const int ConfirmEvery = 4;

    /// <summary>How far past the oldest unconfirmed segment one may be sent: within what the other end keeps out of order (<see cref="MaxReorder"/> and <see cref="MaxReorderBytes"/>).</summary>
    private const int MaxSpan = 1000;

    private sealed class InFlight
    {
        public required byte[] Payload;
        public bool Last;
        public long SentAt;
        public long FirstSentAt;
        public int Retries;
    }

    private readonly Queue<(byte[] Payload, bool Last)> _queue = new();
    private readonly SortedDictionary<uint, InFlight> _inFlight = new();
    private uint _nextSeq;
    private uint _highestConfirmed;          // counts only while _anyConfirmed
    private bool _anyConfirmed;
    private double _roundTripMs;             // smoothed; 0 until known
    private uint _lastNext;                  // the last confirmation from an older version, which names only the first missing one, and how often it came
    private int _sameNext;
    private int _unknownBackoff;             // timeouts so far without a figure for the round trip

    public ReliableChannel(int window = DefaultWindow) => Window = Math.Clamp(window, 8, 1024);

    /// <summary>How many segments may be on their way at once. The ordinary 64 is about 64 KB per round trip, which caps a single connection well below what a home line can carry; a channel that moves big files asks for more.</summary>
    public int Window { get; }

    /// <summary>Segments handed to the channel that the other end has not yet confirmed (the ones waiting for a place in the window, and the ones in it).</summary>
    public int Pending => _queue.Count + _inFlight.Count;

    private uint _expected;
    private readonly Dictionary<uint, (byte[] Payload, bool Last)> _reorder = new();
    private readonly List<byte[]> _assembling = new();
    private int _reorderBytes, _assemblingBytes;

    public uint Expected => _expected;

    public void Enqueue(ReadOnlySpan<byte> message)
    {
        int segments = Math.Max(1, (message.Length + MaxSegment - 1) / MaxSegment);
        if (_queue.Count + segments > MaxQueuedSegments)
            throw new InvalidOperationException("Reliable send queue is full.");

        for (int i = 0; i < segments; i++)
        {
            var chunk = message.Slice(i * MaxSegment, Math.Min(MaxSegment, message.Length - i * MaxSegment));
            _queue.Enqueue((chunk.ToArray(), i == segments - 1));
        }
    }

    // How many segments went out for the first time and how many had to be sent again, for a rough idea of how many are lost on the way. Both are
    // halved once the first passes AgeAt, so that the figure follows the last few hundred segments and not the whole life of the connection.
    private const long AgeAt = 400;
    private long _sentOnce, _sentAgain;

    /// <summary>Segments sent for the first time and segments sent again, over roughly the last few hundred.</summary>
    public (long Sent, long Resent) Transmissions => (_sentOnce, _sentAgain);

    private void Age()
    {
        if (_sentOnce <= AgeAt) return;
        _sentOnce /= 2;
        _sentAgain /= 2;
    }

    public void Pump(long now, Action<uint, bool, byte[]> transmit)
    {
        uint oldest = _inFlight.Count > 0 ? _inFlight.First().Key : _nextSeq;
        while (_inFlight.Count < Window && _nextSeq - oldest < Math.Min(MaxSpan, 2 * Window) && _queue.Count > 0)
        {
            var (payload, last) = _queue.Dequeue();
            uint seq = _nextSeq++;
            _inFlight[seq] = new InFlight { Payload = payload, Last = last, SentAt = now, FirstSentAt = now };
            _sentOnce++;
            Age();
            transmit(seq, last, payload);
        }

        int position = 0;
        bool timedOut = false;
        foreach (var (seq, f) in _inFlight)
        {
            long waited = now - f.SentAt;
            bool late = waited >= ResendAfter(f, position++);
            if (!late && !IsLost(seq, f, waited)) continue;
            timedOut |= late;
            f.SentAt = now;
            f.Retries++;
            _sentAgain++;
            transmit(seq, f.Last, f.Payload);
        }
        // The confirmation of something sent twice gives no figure, so a far end would never be found out if the wait stayed the same.
        if (timedOut && _roundTripMs == 0 && _unknownBackoff < 2) _unknownBackoff++;
    }

    private long ResendAfter(InFlight f, int position)
    {
        long first = _roundTripMs > 0 ? Math.Max(BaseRtoMs, (long)(_roundTripMs * 1.5) + 50)
            : position < ProbesWhenUnknown ? BaseRtoMs << _unknownBackoff
            : UnknownRtoMs;
        return Math.Min(Math.Max(MaxRtoMs, first), first << Math.Min(f.Retries, 4));
    }

    // Later ones came and this did not. Once it has been sent again those say nothing about the second copy, which gets the time it needs.
    private bool IsLost(uint seq, InFlight f, long waited) =>
        ((_anyConfirmed && (int)(_highestConfirmed - seq) >= LostAfter) || (_sameNext >= LostAfter && seq == _lastNext)) && (f.Retries == 0 || waited >= (_roundTripMs > 0 ? _roundTripMs * 1.25 + 20 : BaseRtoMs));

    public long OldestUnackedAge(long now) => _inFlight.Count == 0 ? 0 : now - _inFlight.Values.Min(f => f.FirstSentAt);

    /// <summary>
    /// Takes the segments the other end has confirmed off the list: all before <paramref name="next"/>, and those after it that <paramref name="beyond"/> names
    /// (see <see cref="WriteBeyond"/>; empty from an older version). Returns the shortest time one of them took to be confirmed, or
    /// null when none can say: a segment that was sent again is left out, since the confirmation may be for either copy (Karn's rule).
    /// </summary>
    public double? OnAck(uint next, long now, ReadOnlySpan<byte> beyond = default)
    {
        // An older version confirms every segment that comes, so the same one again and again means that later ones came without it.
        _sameNext = beyond.IsEmpty && next == _lastNext ? _sameNext + 1 : 0;
        _lastNext = next;

        List<uint>? confirmed = null;
        foreach (var seq in _inFlight.Keys)
        {
            int ahead = (int)(seq - next);
            if (ahead > beyond.Length * 8) break;
            if (ahead < 0 || (ahead > 0 && (beyond[(ahead - 1) / 8] & (1 << ((ahead - 1) % 8))) != 0)) (confirmed ??= new()).Add(seq);
        }
        if (confirmed == null) return null;

        double? sample = null;
        foreach (var seq in confirmed)
        {
            _inFlight.Remove(seq, out var f);
            if (f!.Retries == 0) sample = sample is { } best ? Math.Min(best, now - f.FirstSentAt) : now - f.FirstSentAt;
            if (!_anyConfirmed || (int)(seq - _highestConfirmed) > 0) { _highestConfirmed = seq; _anyConfirmed = true; }
        }
        // At least 1, since 0 stands for not known.
        if (sample is { } took) _roundTripMs = _roundTripMs == 0 ? Math.Max(1, took) : Math.Max(1, _roundTripMs * 0.9 + took * 0.1);
        return sample;
    }

    private int _unconfirmed;
    private bool _confirmNow;

    /// <summary>
    /// Whether what has arrived should be confirmed at once: a message is complete, something is missing or came twice, or <see cref="ConfirmEvery"/> segments have
    /// come. Otherwise the rest of the message is on its way and its confirmation serves for these too; <see cref="ConfirmationOwed"/> covers a sender that stops there.
    /// </summary>
    public bool ShouldConfirm => _confirmNow || _unconfirmed >= ConfirmEvery;

    /// <summary>Something has arrived that has not been confirmed.</summary>
    public bool ConfirmationOwed => _confirmNow || _unconfirmed > 0;

    /// <summary>A confirmation is being sent.</summary>
    public void Confirmed() => (_unconfirmed, _confirmNow) = (0, false);

    /// <summary>
    /// What has arrived beyond <see cref="Expected"/> (which has not), a bit for each segment: the lowest bit of the first byte is the one after it. It goes at the end of a
    /// confirmation, where an older version does not look, so that only what is missing is sent again. Empty when nothing is missing.
    /// </summary>
    public byte[] WriteBeyond()
    {
        if (_reorder.Count == 0) return Array.Empty<byte>();
        int furthest = 0;
        foreach (var seq in _reorder.Keys) furthest = Math.Max(furthest, (int)(seq - _expected));
        var bits = new byte[(furthest + 7) / 8];
        foreach (var seq in _reorder.Keys)
        {
            int at = (int)(seq - _expected) - 1;
            bits[at / 8] |= (byte)(1 << (at % 8));
        }
        return bits;
    }

    /// <summary>False when the peer broke a limit; the connection should be closed.</summary>
    public bool OnSegment(uint seq, bool last, byte[] payload, List<byte[]> delivered)
    {
        int ahead = (int)(seq - _expected);
        _unconfirmed++;
        _confirmNow |= ahead != 0 || last || _reorder.Count > 0;
        if (ahead < 0 || ahead >= MaxReorder || _reorder.ContainsKey(seq)) return true;
        if (ahead > 0 && _reorderBytes + payload.Length > MaxReorderBytes) return true;
        _reorder[seq] = (payload, last);
        _reorderBytes += payload.Length;

        while (_reorder.Remove(_expected, out var seg))
        {
            _expected++;
            _reorderBytes = Math.Max(0, _reorderBytes - seg.Payload.Length);
            _assemblingBytes += seg.Payload.Length;
            if (_assemblingBytes > MaxMessageBytes)
            {
                _assembling.Clear();
                _assemblingBytes = 0;
                _reorder.Clear();
                _reorderBytes = 0;
                return false;
            }
            _assembling.Add(seg.Payload);
            if (!seg.Last) continue;

            delivered.Add(_assembling.Count == 1 ? _assembling[0] : _assembling.SelectMany(a => a).ToArray());
            _assembling.Clear();
            _assemblingBytes = 0;
        }
        return true;
    }
}
