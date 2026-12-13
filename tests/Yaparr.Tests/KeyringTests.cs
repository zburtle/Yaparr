using System.Security.Cryptography;
using Yaparr.Identity;

namespace Yaparr.Tests;

/// <summary>The Linux keyring protection of the secrets, with a keyring of the test's own.</summary>
public sealed class KeyringTests : IDisposable
{
    private sealed class Fake : ISystemKeyring
    {
        public readonly Dictionary<string, byte[]> Keys = new();
        public bool Down, Forgets, ShowsNothing;
        public TimeSpan Patience { get; set; }
        public KeyringKey? Lookup(string? id)
        {
            if (Down) throw new KeyringUnavailableException("locked");
            if (ShowsNothing && id == null) return null;
            var found = id ?? Keys.Keys.FirstOrDefault();
            return found != null && Keys.TryGetValue(found, out var key) ? new KeyringKey(found, key) : null;
        }
        public void Store(KeyringKey key)
        {
            if (Down) throw new KeyringUnavailableException("locked");
            if (!Forgets) Keys[key.Id] = key.Key;
        }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("yaparr-keyring-").FullName;
    private string Identity => Path.Combine(_dir, "identity.key");
    private static readonly byte[] Secret = "the account's key"u8.ToArray();

    public void Dispose()
    {
        SecretStore.TestKeyring.Value = null;
        Directory.Delete(_dir, recursive: true);
    }

    // As a new run of the app would: the keyring's contents stay, what was read from it does not.
    private void Run(Fake keyring) => SecretStore.TestKeyring.Value = new KeyringSeal(keyring);

    [Fact]
    public void With_a_keyring_files_are_sealed_and_open_again_in_a_later_run()
    {
        var keyring = new Fake();
        Run(keyring);
        File.WriteAllBytes(Identity, Secret);      // from before there was protection
        SecretStore.StartKeyring(_dir);
        Assert.True(SecretStore.Upgrade(Identity));
        Assert.False(SecretStore.Upgrade(Identity));
        var onDisk = File.ReadAllBytes(Identity);
        Assert.True(SecretStore.IsSealed(onDisk));
        Assert.Equal(-1, onDisk.AsSpan().IndexOf(Secret));

        Assert.Equal(TimeSpan.FromSeconds(30), keyring.Patience);   // nothing to open yet: not waited for long
        Run(keyring);
        SecretStore.StartKeyring(_dir);
        Assert.Equal(TimeSpan.FromMinutes(2), keyring.Patience);
        Assert.Equal(Secret, SecretStore.ReadAllBytes(Identity));
        Assert.Equal("secret", SecretStore.OpenText(SecretStore.SealText("secret")));
        Assert.StartsWith("keyring:", SecretStore.SealText("secret"));
    }

    [Fact]
    public void Without_a_keyring_nothing_sealed_yet_stays_as_it_was()
    {
        Run(new Fake { Down = true });
        var notes = new List<string>();
        SecretStore.StartKeyring(_dir, notes.Add);
        SecretStore.WriteAllBytes(Identity, Secret);
        Assert.Equal(Secret, File.ReadAllBytes(Identity));
        Assert.Single(notes);
    }

    [Fact]
    public void A_keyring_that_does_not_keep_the_key_is_not_used()
    {
        Run(new Fake { Forgets = true });
        SecretStore.StartKeyring(_dir);
        SecretStore.WriteAllBytes(Identity, Secret);
        Assert.Equal(Secret, File.ReadAllBytes(Identity));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("reset")]
    [InlineData("another key")]
    public void Sealed_files_the_keyring_cannot_open_stop_the_start_and_are_left_alone(string how)
    {
        var keyring = new Fake();
        Run(keyring);
        SecretStore.StartKeyring(_dir);
        SecretStore.WriteAllBytes(Identity, Secret);
        var sealedData = File.ReadAllBytes(Identity);

        if (how == "locked") keyring.Down = true;
        else if (how == "reset") keyring.Keys.Clear();
        else keyring.Keys[keyring.Keys.Keys.Single()] = RandomNumberGenerator.GetBytes(32);
        Run(keyring);
        Assert.Throws<KeyringUnavailableException>(() => SecretStore.StartKeyring(_dir));
        if (how != "another key") Assert.False(SecretStore.Upgrade(Identity));
        Assert.Equal(sealedData, File.ReadAllBytes(Identity));
        // A keyring that was reset is not given a new key over the files sealed with the old one.
        if (how == "reset") Assert.Empty(keyring.Keys);
    }

    [Fact]
    public void A_keyring_that_shows_no_key_does_not_have_the_old_one_written_over()
    {
        var keyring = new Fake();
        Run(keyring);
        SecretStore.StartKeyring(_dir);
        SecretStore.WriteAllBytes(Identity, Secret);

        // Another data folder, started while the keyring was locked and said it had nothing: it gets a key of its own.
        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        keyring.ShowsNothing = true;
        Run(keyring);
        SecretStore.StartKeyring(other);
        SecretStore.WriteAllBytes(Path.Combine(other, "identity.key"), Secret);
        Assert.Equal(2, keyring.Keys.Count);

        keyring.ShowsNothing = false;
        Run(keyring);
        SecretStore.StartKeyring(_dir);
        Assert.Equal(Secret, SecretStore.ReadAllBytes(Identity));
        Assert.Equal(Secret, SecretStore.ReadAllBytes(Path.Combine(other, "identity.key")));
    }

    [Fact]
    public void An_app_lock_goes_under_the_keyring()
    {
        var keyring = new Fake();
        Run(keyring);
        SecretStore.StartKeyring(_dir);
        SecretStore.WriteAllBytes(Identity, Secret);
        AppLock.Enable(_dir, "a passphrase");
        try
        {
            Assert.True(SecretStore.IsSealed(File.ReadAllBytes(Identity)));
            Assert.Equal(Secret, SecretStore.ReadAllBytes(Identity));
            AppLock.Forget(_dir);
            Assert.Throws<ProfileLockedException>(() => SecretStore.ReadAllBytes(Identity));
            Assert.True(AppLock.Disable(_dir, "a passphrase"));
            Assert.Equal(Secret, SecretStore.ReadAllBytes(Identity));
        }
        finally { AppLock.Forget(_dir); }
    }
}
