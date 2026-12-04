using System.Text;
using System.Text.Json.Nodes;
using Yaparr.Updates;

namespace Yaparr.Tests;

public class UpdateSignatureTests
{
    private const string Name = "Yaparr-1.2.3-x64.msi";
    private static readonly string Sha = new('a', 64);
    private static readonly (string PrivateKey, UpdatePublicKey PublicKey) Key = UpdateSignature.NewKey();

    private static byte[] Signed(string privateKey, string version = "1.2.3") =>
        UpdateSignature.Sign(privateKey, new UpdateManifest(version, [new UpdateFile(Name, 10, Sha)]));

    private static byte[] Changed(byte[] signed, string field, Func<string, string> change)
    {
        var json = JsonNode.Parse(signed)!;
        json[field] = change(json[field]!.GetValue<string>());
        return Encoding.UTF8.GetBytes(json.ToJsonString());
    }

    private static string Flip(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        bytes[bytes.Length / 2] ^= 1;
        return Convert.ToBase64String(bytes);
    }

    [Fact]
    public void A_signed_release_gives_the_checksum_of_a_listed_installer() =>
        Assert.Equal(Sha, UpdateSignature.Sha256For(Signed(Key.PrivateKey), Key.PublicKey, "1.2.3", Name));

    [Fact]
    public void Another_version_another_file_or_no_key_gives_nothing()
    {
        var signed = Signed(Key.PrivateKey);
        Assert.Null(UpdateSignature.Sha256For(signed, Key.PublicKey, "1.2.4", Name));
        Assert.Null(UpdateSignature.Sha256For(signed, Key.PublicKey, "1.2.3", "other.msi"));
        Assert.Null(UpdateSignature.Sha256For(signed, null, "1.2.3", Name));
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("ecdsa")]
    [InlineData("mlDsa")]
    public void Changing_any_part_is_refused(string field) =>
        Assert.Null(UpdateSignature.Read(Changed(Signed(Key.PrivateKey), field, Flip), Key.PublicKey));

    [Fact]
    public void Both_signatures_have_to_be_made_with_the_key()
    {
        var other = UpdateSignature.NewKey();
        Assert.Null(UpdateSignature.Read(Signed(other.PrivateKey), Key.PublicKey));
        // One half of the right key and one half of another is not enough.
        var (ours, theirs) = (Key.PrivateKey.Split('.'), other.PrivateKey.Split('.'));
        Assert.Null(UpdateSignature.Read(Signed(ours[0] + "." + theirs[1]), Key.PublicKey));
        Assert.Null(UpdateSignature.Read(Signed(theirs[0] + "." + ours[1]), Key.PublicKey));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"manifest\":\"%\",\"ecdsa\":\"\",\"mlDsa\":\"\"}")]
    public void What_is_not_a_signed_manifest_is_refused(string text) =>
        Assert.Null(UpdateSignature.Read(Encoding.UTF8.GetBytes(text), Key.PublicKey));

    [Fact]
    public void Something_too_long_is_not_read() => Assert.Null(UpdateSignature.Read(new byte[UpdateSignature.MaxLength + 1], Key.PublicKey));

    // Without a key built in the app accepts no update at all, so a release must never be made that way.
    [Fact]
    public void The_app_has_a_release_key_built_in() => Assert.NotNull(UpdateSignature.ReleaseKey);
}
