using System.Buffers.Binary;

namespace Yaparr.Chat;

/// <summary>
/// What the lists of one stream have said (the fingerprint each number is to have, see <see cref="MediaWire"/>), and the packets that came before their list
/// did, which wait a moment for it.
/// </summary>
internal sealed class PacketLists
{
    private const int Size = 8192, MaxHeld = 512, HeldMs = 2000;

    public enum Verdict { Good, Bad, Held }

    private readonly object _gate = new();
    private readonly (uint Seq, UInt128 Print, bool Set)[] _said = new (uint, UInt128, bool)[Size];
    private readonly Dictionary<uint, (byte[] Packet, long At)> _held = new();

    public int Waiting { get { lock (_gate) return _held.Count; } }

    /// <summary>Whether a listed packet is what was listed under its number; when nothing has been listed under it yet, it is kept for when something is.</summary>
    public Verdict Offer(uint seq, ReadOnlySpan<byte> packet, long now)
    {
        var print = MediaWire.Fingerprint(packet);
        lock (_gate)
        {
            var slot = _said[seq % Size];
            if (slot.Set && slot.Seq == seq) return slot.Print == print ? Verdict.Good : Verdict.Bad;
            if (_held.Count >= MaxHeld)
            {
                foreach (var old in _held.Where(kv => now - kv.Value.At > HeldMs).Select(kv => kv.Key).ToList()) _held.Remove(old);
                if (_held.Count >= MaxHeld) _held.Remove(_held.MinBy(kv => kv.Value.At).Key);
            }
            _held[seq] = (packet.ToArray(), now);
            return Verdict.Held;
        }
    }

    /// <summary>
    /// Takes a list whose signature has been checked (the list's number and what follows its header), and gives the packets that were waiting for it, in order,
    /// those that are what it says.
    /// </summary>
    public List<byte[]> Take(uint listSeq, ReadOnlySpan<byte> payload, long now)
    {
        var released = new List<byte[]>();
        if (payload.Length < 2) return released;
        int count = BinaryPrimitives.ReadUInt16BigEndian(payload);
        if (payload.Length != 2 + count * MediaWire.FingerprintSize) return released;
        lock (_gate)
        {
            for (int i = 0; i < count; i++)
            {
                uint seq = listSeq + 1 + (uint)i;
                var print = BinaryPrimitives.ReadUInt128BigEndian(payload[(2 + i * MediaWire.FingerprintSize)..]);
                _said[seq % Size] = (seq, print, true);
                if (_held.Remove(seq, out var waiting) && now - waiting.At <= HeldMs && MediaWire.Fingerprint(waiting.Packet) == print) released.Add(waiting.Packet);
            }
        }
        return released;
    }
}
