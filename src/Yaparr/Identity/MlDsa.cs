using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Yaparr.Identity;

/// <summary>
/// ML-DSA-65 (FIPS 204), the post-quantum signature an account has beside its ECDSA one (see <c>docs/post-quantum-signatures.md</c>). A key is made from a
/// 32-byte seed of its own random bytes, never from the ECDSA key: whoever worked that one out from its public half would otherwise have this one too.
/// </summary>
internal static class MlDsa
{
    public const int SeedLength = 32, PublicKeyLength = 1952, SignatureLength = 3309;

    private static readonly MLDsaParameters Parameters = MLDsaParameters.ml_dsa_65;
    private static readonly SecureRandom Random = new();

    public static byte[] NewSeed()
    {
        var seed = new byte[SeedLength];
        Random.NextBytes(seed);
        return seed;
    }

    public static byte[] PublicKey(byte[] seed) => MLDsaPrivateKeyParameters.FromSeed(Parameters, seed).GetPublicKeyEncoded();

    public static byte[] Sign(byte[] seed, byte[] data)
    {
        var signer = new MLDsaSigner(Parameters, deterministic: false);
        signer.Init(true, new ParametersWithRandom(MLDsaPrivateKeyParameters.FromSeed(Parameters, seed), Random));
        signer.BlockUpdate(data, 0, data.Length);
        return signer.GenerateSignature();
    }

    /// <summary>False for a signature that is not good, and for a key or signature that is not one.</summary>
    public static bool Verify(byte[] publicKey, byte[] data, byte[] signature)
    {
        if (publicKey.Length != PublicKeyLength || signature.Length != SignatureLength) return false;
        try
        {
            var signer = new MLDsaSigner(Parameters, deterministic: false);
            signer.Init(false, MLDsaPublicKeyParameters.FromEncoding(Parameters, publicKey));
            signer.BlockUpdate(data, 0, data.Length);
            return signer.VerifySignature(signature);
        }
        catch (ArgumentException) { return false; }
    }
}
