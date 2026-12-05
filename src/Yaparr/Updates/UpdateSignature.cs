using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Updates;

/// <summary>One installer of a release.</summary>
public sealed record UpdateFile(string Name, long Size, string Sha256);

/// <summary>What a release holds. The version is part of what is signed, so an older release cannot be passed off as a newer one.</summary>
public sealed record UpdateManifest(string Version, IReadOnlyList<UpdateFile> Files, int SecurityLevel = 0);

/// <summary>The public half of the key releases are signed with, both parts in base64.</summary>
public sealed record UpdatePublicKey(string Ecdsa, string MlDsa);

/// <summary>
/// Signed updates for the desktop app. A release carries <see cref="AssetName"/>: the list of its installers with their SHA-256 checksums, signed with
/// ECDSA P-256 and with ML-DSA-65. Both signatures have to be good, so forging one takes breaking both. See <c>docs/installer-and-updates.md</c>.
/// </summary>
public static class UpdateSignature
{
    public const string AssetName = "update-manifest.json";

    /// <summary>A signed manifest is a few kilobytes; nothing longer than this is read.</summary>
    public const int MaxLength = 64 * 1024;

    /// <summary>The key this project's releases are signed with. Null would mean no update is accepted.</summary>
    public static readonly UpdatePublicKey? ReleaseKey = new(
        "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");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Signed(string? Manifest, string? Ecdsa, string? MlDsa);

    /// <summary>A new signing key. The private key is one line, to be kept secret.</summary>
    public static (string PrivateKey, UpdatePublicKey PublicKey) NewKey()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var seed = Identity.MlDsa.NewSeed();
        var secret = Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()) + "." + Convert.ToBase64String(seed);
        return (secret, new UpdatePublicKey(Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(Identity.MlDsa.PublicKey(seed))));
    }

    /// <summary>The contents of <see cref="AssetName"/> for a release.</summary>
    public static byte[] Sign(string privateKey, UpdateManifest manifest)
    {
        var parts = privateKey.Trim().Split('.');
        if (parts.Length != 2) throw new FormatException("This is not an update signing key.");
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(parts[0]), out _);
        var payload = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        var data = SignedBytes(payload);
        return JsonSerializer.SerializeToUtf8Bytes(new Signed(
            Convert.ToBase64String(payload),
            Convert.ToBase64String(ecdsa.SignData(data, HashAlgorithmName.SHA256)),
            Convert.ToBase64String(Identity.MlDsa.Sign(Convert.FromBase64String(parts[1]), data))), Json);
    }

    /// <summary>The manifest, if both signatures on it are good for this key; otherwise null.</summary>
    public static UpdateManifest? Read(byte[] signed, UpdatePublicKey key)
    {
        if (signed.Length > MaxLength) return null;
        try
        {
            var file = JsonSerializer.Deserialize<Signed>(signed, Json);
            if (file is not { Manifest: { } manifest, Ecdsa: { } classical, MlDsa: { } quantum }) return null;
            var payload = Convert.FromBase64String(manifest);
            var data = SignedBytes(payload);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key.Ecdsa), out _);
            if (!ecdsa.VerifyData(data, Convert.FromBase64String(classical), HashAlgorithmName.SHA256)) return null;
            if (!Identity.MlDsa.Verify(Convert.FromBase64String(key.MlDsa), data, Convert.FromBase64String(quantum))) return null;
            return JsonSerializer.Deserialize<UpdateManifest>(payload, Json);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException) { return null; }
    }

    /// <summary>
    /// The checksum the named installer must have, taken from a signed manifest for exactly this version; null when there is no key, the signatures are
    /// not good, the manifest is for another version, or it does not list the installer.
    /// </summary>
    public static string? Sha256For(byte[] signed, UpdatePublicKey? key, string version, string name)
    {
        if (key is null || Read(signed, key) is not { } manifest || manifest.Version != version) return null;
        var file = manifest.Files?.FirstOrDefault(f => f?.Name == name);
        return file != null && UpdateVerifier.IsSha256(file.Sha256) ? file.Sha256 : null;
    }

    // The prefix keeps a signature made for anything else from standing in for a release.
    private static byte[] SignedBytes(byte[] payload) => [.. Encoding.ASCII.GetBytes("yaparr-update-v1\n"), .. payload];
}
