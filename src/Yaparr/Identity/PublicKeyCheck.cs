using System.Security.Cryptography;

namespace Yaparr.Identity;

/// <summary>
/// Checks signatures made with one key, which is read once and kept. <see cref="PeerIdentity.Verify"/> reads the key for every signature, which costs several
/// times what the check itself does: a stream has hundreds of packets a second, each one signed.
/// </summary>
internal sealed class PublicKeyCheck(byte[] publicKeySpki)
{
    private readonly object _gate = new();
    private ECDsa? _key;
    private bool _bad;   // not a key: nothing it "signed" is taken

    public bool Verify(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        lock (_gate)   // an ECDsa is not for two threads at once
        {
            if (_bad) return false;
            try
            {
                if (_key == null)
                {
                    var key = ECDsa.Create();
                    key.ImportSubjectPublicKeyInfo(publicKeySpki, out _);
                    _key = key;
                }
                return _key.VerifyData(data, signature, HashAlgorithmName.SHA256);
            }
            catch (CryptographicException)
            {
                if (_key == null) _bad = true;
                return false;
            }
        }
    }
}
