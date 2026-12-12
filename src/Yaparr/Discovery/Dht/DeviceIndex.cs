using Yaparr.Identity;

namespace Yaparr.Discovery.Dht;

/// <summary>
/// The devices of one person, kept in the DHT under a key everyone can work out from the person's account id, so that someone who only knows the account id can find every device,
/// not just the first one (whose own id the account id is). It lists device keys, each with the account's certificate for it; a reader checks every one, so a forged or half-overwritten
/// list can at worst hide a device until its next refresh, never add one that is not the person's. The addresses stay in each device's own record (<see cref="PeerRecord"/>).
/// </summary>
public static class DeviceIndex
{
    public const int MaxDevices = 6;
    public static byte[] SaltBytes { get; } = System.Text.Encoding.ASCII.GetBytes("yaparr-devices");

    public sealed record Entry(PeerId Id, byte[] Key, byte[] Certificate);

    public static byte[] Encode(byte[] accountPublicKey, IEnumerable<Entry> devices)
    {
        var list = new List<object>();
        foreach (var d in devices.Take(MaxDevices))
        {
            var candidate = new List<object>(list) { new BDict { ["k"] = d.Key, ["c"] = d.Certificate } };
            var bytes = Bencode.Encode(new BDict { ["a"] = accountPublicKey, ["d"] = candidate });
            if (bytes.Length > MutableItem.MaxValueLength) break;
            list = candidate;
        }
        return Bencode.Encode(new BDict { ["a"] = accountPublicKey, ["d"] = list });
    }

    /// <summary>The devices in a stored list that the account really vouches for; empty if the list is not this account's or is damaged.</summary>
    public static IReadOnlyList<Entry> Decode(PeerId account, ReadOnlySpan<byte> value)
    {
        var result = new List<Entry>();
        try
        {
            if (Bencode.Decode(value) is not BDict d || d.Bytes("a") is not { } accountKey || d.List("d") is not { } list) return result;
            if (PeerId.FromPublicKey(accountKey) != account) return result;
            foreach (var item in list.OfType<BDict>())
            {
                if (item.Bytes("k") is not { } key || item.Bytes("c") is not { } cert) continue;
                if (!PeerIdentity.VerifyDevice(accountKey, key, cert)) continue;
                var id = PeerId.FromPublicKey(key);
                if (result.Any(e => e.Id == id)) continue;
                result.Add(new Entry(id, key, cert));
                if (result.Count >= MaxDevices) break;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException) { result.Clear(); }
        return result;
    }
}
