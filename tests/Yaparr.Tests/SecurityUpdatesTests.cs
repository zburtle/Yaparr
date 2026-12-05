using Yaparr.Updates;

namespace Yaparr.Tests;

public class SecurityUpdatesTests
{
    [Fact]
    public void The_level_is_read_from_a_signed_manifest_only_with_good_signatures()
    {
        var (privateKey, publicKey) = UpdateSignature.NewKey();
        var signed = UpdateSignature.Sign(privateKey, new UpdateManifest("2.0.0", [], 3));
        Assert.Equal(3, SecurityUpdates.LevelIn(signed, publicKey));
        Assert.Null(SecurityUpdates.LevelIn(signed, UpdateSignature.NewKey().PublicKey));
        Assert.Null(SecurityUpdates.LevelIn(signed, null));
    }

    [Fact]
    public void Only_a_version_with_a_lower_level_is_behind()
    {
        Assert.True(SecurityUpdates.Behind(2, own: 1));
        Assert.False(SecurityUpdates.Behind(1, own: 1));
        Assert.False(SecurityUpdates.Behind(0, own: 1));
    }
}
