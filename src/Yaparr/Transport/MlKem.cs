using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Yaparr.Transport;

/// <summary>
/// ML-KEM-768 (FIPS 203), the post-quantum half of a connection's key exchange (see <c>docs/post-quantum.md</c>). BouncyCastle on every platform: .NET's own
/// depends on the operating system, which not every system we run on has.
/// </summary>
internal static class MlKem
{
    public const int PublicKeyLength = 1184, CiphertextLength = 1088, SecretLength = 32;

    private static readonly MLKemParameters Parameters = MLKemParameters.ml_kem_768;
    private static readonly SecureRandom Random = new();

    public static MLKemPrivateKeyParameters GenerateKey(out byte[] publicKey)
    {
        var generator = new MLKemKeyPairGenerator();
        generator.Init(new MLKemKeyGenerationParameters(Random, Parameters));
        var pair = generator.GenerateKeyPair();
        publicKey = ((MLKemPublicKeyParameters)pair.Public).GetEncoded();
        return (MLKemPrivateKeyParameters)pair.Private;
    }

    /// <summary>Makes a secret for the owner of <paramref name="publicKey"/>, and what to send them so they get it too. Throws on a key that is not one.</summary>
    public static (byte[] Ciphertext, byte[] Secret) Encapsulate(byte[] publicKey)
    {
        var encapsulator = new MLKemEncapsulator(Parameters);
        encapsulator.Init(new ParametersWithRandom(MLKemPublicKeyParameters.FromEncoding(Parameters, publicKey), Random));
        var ciphertext = new byte[encapsulator.EncapsulationLength];
        var secret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(ciphertext, secret);
        return (ciphertext, secret);
    }

    public static byte[] Decapsulate(MLKemPrivateKeyParameters key, byte[] ciphertext)
    {
        var decapsulator = new MLKemDecapsulator(Parameters);
        decapsulator.Init(key);
        var secret = new byte[decapsulator.SecretLength];
        decapsulator.Decapsulate(ciphertext, secret);
        return secret;
    }
}
