using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Files Windows sealed for someone else (or before an administrator reset the password): nothing is started and nothing is touched.
public sealed class SealedFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-sealed-" + Guid.NewGuid().ToString("N"));

    public SealedFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // The mark of a sealed file over bytes that DPAPI will not open.
    private static byte[] Foreign() => [.. "YPSEC1"u8, 1, 2, 3, 4, 5, 6, 7, 8];

    private void Write(string name, byte[] data) => File.WriteAllBytes(Path.Combine(_dir, name), data);

    [Fact]
    public void Windows_stops_rather_than_start_over_when_it_can_open_none_of_the_files()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var name in new[] { "identity.key", "identity.key.good", "history.key", "settings.json" }) Write(name, Foreign());

        var ex = Assert.Throws<SealedFilesUnreadableException>(() => SecretStore.StartKeyring(_dir));

        Assert.Equal(Foreign(), File.ReadAllBytes(Path.Combine(_dir, "identity.key")));
        Assert.Equal(4, Directory.GetFiles(_dir).Length);
        var told = StartupFailure.Describe(ex, _dir);
        Assert.Contains("Nothing has been changed", told);
        Assert.Contains(_dir, told);
    }

    [Fact]
    public void One_damaged_file_is_left_to_be_repaired()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("identity.key", Foreign());
        Write("identity.key.good", SecretStore.Seal([9, 9, 9]));

        SecretStore.StartKeyring(_dir);
    }

    [Fact]
    public void A_new_folder_a_plain_one_and_one_being_logged_out_of_start()
    {
        SecretStore.StartKeyring(_dir);
        Write("identity.key", [1, 2, 3]);
        SecretStore.StartKeyring(_dir);
        Write("identity.key", Foreign());
        Write("logout.pending", "1"u8.ToArray());
        SecretStore.StartKeyring(_dir);
    }
}
