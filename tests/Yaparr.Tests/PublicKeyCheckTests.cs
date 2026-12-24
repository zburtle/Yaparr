using System.Security.Cryptography;
using Yaparr.Identity;

namespace Yaparr.Tests;

public class PublicKeyCheckTests
{
    [Fact]
    public void A_key_that_is_kept_answers_as_one_read_each_time_does()
    {
        using var signer = PeerIdentity.Generate();
        using var other = PeerIdentity.Generate();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var check = new PublicKeyCheck(key.ExportSubjectPublicKeyInfo());
        var data = new byte[] { 1, 2, 3 };
        var signature = key.SignData(data, HashAlgorithmName.SHA256);

        Assert.True(check.Verify(data, signature));
        Assert.True(check.Verify(data, signature));
        Assert.False(check.Verify(new byte[] { 1, 2, 4 }, signature));
        Assert.False(check.Verify(data, other.Sign(data)));
        Assert.False(check.Verify(data, signature.AsSpan(1)));
        Assert.True(check.Verify(data, signature));   // a bad one in between changes nothing
        Assert.False(new PublicKeyCheck(new byte[] { 9, 9 }).Verify(data, signature));
    }
}
