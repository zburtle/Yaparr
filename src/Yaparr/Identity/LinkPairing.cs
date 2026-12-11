using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yaparr.Identity;

/// <summary>
/// The pieces of linking a device with a one-time code (see <c>ChatNode.OfferLink</c>). The code is only a passphrase (about 100 bits); it holds no key. The new device finds the one
/// that made the code on a meeting place named by the passphrase, proves it knows the passphrase, and only then is sent its identity, sealed with a key from the same
/// passphrase. The device that made the code stops answering after the first device is linked (or after a few wrong tries, or after ten minutes), so a copy of the code is useless.
/// </summary>
public static class LinkPairing
{
    public const string Prefix = "YLNK2.";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A passphrase with about 100 bits of randomness, in groups of four: <c>K7QD-M3XF-9PLR-2WTE-HV8N</c>.</summary>
    public static string NewPassphrase() => DeviceLink.GeneratePassphrase();

    /// <summary>What is shown as a code, and in a QR code: the passphrase with a mark that says what it is for.</summary>
    public static string Code(string passphrase) => Prefix + Format(passphrase);

    /// <summary>Takes a code as it was typed, pasted or scanned (with or without its mark, in any case, with or without dashes). False if it is not twenty letters and digits.</summary>
    public static bool TryParseCode(string? text, out string passphrase)
    {
        passphrase = "";
        var t = (text ?? "").Trim();
        if (t.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) t = t[Prefix.Length..];
        var normal = Normalize(t);
        if (normal.Length != 20 || normal.Any(c => !Alphabet.Contains(c))) return false;
        passphrase = Format(normal);
        return true;
    }

    /// <summary>Whether this is what a QR code or a copy of a code carries: marked as a one-time code, not just twenty letters (so no other QR code passes for one).</summary>
    public static bool IsCode(string? text) => (text ?? "").TrimStart().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && TryParseCode(text, out _);

    private static string Normalize(string text) => new string((text ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    private static string Format(string passphrase)
    {
        var normal = Normalize(passphrase);
        return string.Join('-', Enumerable.Range(0, (normal.Length + 3) / 4).Select(g => normal.Substring(g * 4, Math.Min(4, normal.Length - g * 4))));
    }

    /// <summary>The meeting place on the network: a hash of the passphrase, so the passphrase itself is never put out.</summary>
    internal static byte[] Topic(string passphrase) => SHA1.HashData(Encoding.UTF8.GetBytes("yaparr/link/v2/" + Normalize(passphrase)));

    private static byte[] Key(string passphrase) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(Normalize(passphrase)), 32, salt: Encoding.ASCII.GetBytes("yaparr-link-v2"), info: Encoding.ASCII.GetBytes("key"));

    /// <summary>What the new device sends to show it knows the passphrase, tied to a number it made up so that it cannot be replayed.</summary>
    internal static byte[] Proof(string passphrase, byte[] clientNonce) =>
        HMACSHA256.HashData(Key(passphrase), Cat(Encoding.ASCII.GetBytes("req"), clientNonce));

    internal static bool ProofOk(string passphrase, byte[] clientNonce, byte[] proof) =>
        proof.Length == 32 && CryptographicOperations.FixedTimeEquals(Proof(passphrase, clientNonce), proof);

    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(x => x).ToArray();

    private sealed record Grant(int V, string Identity, string Name);

    private static byte[] SessionKey(string passphrase, byte[] clientNonce, byte[] serverNonce) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Key(passphrase), 32, salt: Cat(clientNonce, serverNonce), info: Encoding.ASCII.GetBytes("grant"));

    /// <summary>Seals what the new device is given (its identity, and your name), so that only someone who knows the passphrase can read it, and who made it is proved too.</summary>
    internal static byte[] Seal(string passphrase, byte[] clientNonce, byte[] serverNonce, PeerIdentity device, string name)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Grant(1, Convert.ToBase64String(device.Export()), name), Json);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(SessionKey(passphrase, clientNonce, serverNonce), 16)) aes.Encrypt(nonce, plain, cipher, tag, Cat(clientNonce, serverNonce));
        return Cat(nonce, tag, cipher);
    }

    /// <summary>Opens what <see cref="Seal"/> made. Throws <see cref="CryptographicException"/> when it was not made by someone who knows the passphrase.</summary>
    internal static LinkedProfile Unseal(string passphrase, byte[] clientNonce, byte[] serverNonce, byte[] sealedBytes)
    {
        if (sealedBytes.Length < 12 + 16 + 2) throw new CryptographicException("The answer was damaged.");
        var nonce = sealedBytes[..12];
        var tag = sealedBytes[12..28];
        var cipher = sealedBytes[28..];
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(SessionKey(passphrase, clientNonce, serverNonce), 16))
        {
            try { aes.Decrypt(nonce, cipher, tag, plain, Cat(clientNonce, serverNonce)); }
            catch (AuthenticationTagMismatchException) { throw new CryptographicException("The answer did not come from the device that made the code."); }
        }
        var grant = JsonSerializer.Deserialize<Grant>(plain, Json);
        if (grant is not { V: 1 }) throw new CryptographicException("The answer was from a newer version of Yaparr.");
        return new LinkedProfile(PeerIdentity.Import(Convert.FromBase64String(grant.Identity)), grant.Name, Array.Empty<Yaparr.Chat.AccountEntry>());
    }
}
