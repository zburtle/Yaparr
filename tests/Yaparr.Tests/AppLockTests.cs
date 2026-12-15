using Yaparr.AppCore;
using Yaparr.Identity;
using Xunit;

namespace Yaparr.Tests;

public sealed class AppLockTests : IDisposable
{
    private const string Passphrase = "correct horse battery", Other = "staple of the battery";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yaparr-lock-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        AppLock.Forget(_dir);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_locked_profile_gives_nothing_until_the_passphrase_is_entered()
    {
        var data = new AppData(_dir);
        var identity = data.LoadOrCreateIdentity();
        data.SaveSettings(new AppSettings { DisplayName = "Alice" });
        AppLock.Enable(_dir, Passphrase);
        Assert.Equal("Alice", data.LoadSettings().DisplayName);

        AppLock.Forget(_dir);   // as after a restart
        data = new AppData(_dir);
        Assert.True(AppLock.IsLocked(_dir));
        Assert.Throws<ProfileLockedException>(() => data.LoadOrCreateIdentity());
        Assert.Throws<ProfileLockedException>(() => data.LoadSettings());
        Assert.Throws<ProfileLockedException>(() => data.SaveSettings(new AppSettings()));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.unreadable"));   // a locked file is not a damaged one

        Assert.False(AppLock.TryUnlock(_dir, Other));
        Assert.True(AppLock.TryUnlock(_dir, Passphrase));
        Assert.Equal(identity.Id, data.LoadOrCreateIdentity().Id);
        Assert.Equal("Alice", data.LoadSettings().DisplayName);
    }

    [Fact]
    public void Copies_of_the_files_are_locked_too_and_turning_it_off_opens_them()
    {
        var data = new AppData(_dir);
        data.LoadOrCreateIdentity();   // keeps identity.key.good beside it
        var copy = Path.Combine(_dir, "identity.key.good");
        var before = SecretStore.ReadAllBytes(copy);
        AppLock.Enable(_dir, Passphrase);
        AppLock.Forget(_dir);
        Assert.Throws<ProfileLockedException>(() => SecretStore.ReadAllBytes(copy));

        Assert.False(AppLock.Disable(_dir, Other));
        Assert.True(AppLock.Disable(_dir, Passphrase));
        Assert.False(AppLock.IsEnabled(_dir));
        Assert.Equal(before, SecretStore.ReadAllBytes(copy));
    }

    [Fact]
    public void The_key_can_be_kept_elsewhere_and_opens_the_lock_without_the_passphrase()
    {
        var data = new AppData(_dir);
        var identity = data.LoadOrCreateIdentity();
        Assert.Null(AppLock.ExportKey(_dir));   // no lock yet
        AppLock.Enable(_dir, Passphrase);
        var key = AppLock.ExportKey(_dir)!;
        Assert.Equal(32, key.Length);

        AppLock.Forget(_dir);   // as after a restart
        Assert.Null(AppLock.ExportKey(_dir));   // shut: nothing to give
        Assert.False(AppLock.TryUnlockWithKey(_dir, new byte[32]));   // some other key
        Assert.False(AppLock.TryUnlockWithKey(_dir, new byte[5]));
        Assert.True(AppLock.IsLocked(_dir));
        Assert.True(AppLock.TryUnlockWithKey(_dir, key));
        Assert.False(AppLock.IsLocked(_dir));
        Assert.Equal(identity.Id, new AppData(_dir).LoadOrCreateIdentity().Id);
    }

    [Fact]
    public void A_changed_passphrase_keeps_the_kept_key_good_and_turning_the_lock_off_or_on_takes_it_away()
    {
        new AppData(_dir).LoadOrCreateIdentity();
        AppLock.Enable(_dir, Passphrase);
        var key = AppLock.ExportKey(_dir)!;
        var kept = Path.Combine(_dir, AppLock.BiometricFileName);
        File.WriteAllBytes(kept, [1, 2, 3]);   // what a phone keeps

        Assert.True(AppLock.Change(_dir, Passphrase, Other));
        Assert.True(File.Exists(kept));
        AppLock.Forget(_dir);
        Assert.True(AppLock.TryUnlockWithKey(_dir, key));

        Assert.True(AppLock.Disable(_dir, Other));
        Assert.False(File.Exists(kept));
        File.WriteAllBytes(kept, [1, 2, 3]);
        AppLock.Enable(_dir, Passphrase);   // a new key: the old one kept would open nothing
        Assert.False(File.Exists(kept));
        AppLock.Forget(_dir);
        Assert.False(AppLock.TryUnlockWithKey(_dir, key));
    }

    [Theory]
    [InlineData("wrong")]
    [InlineData("")]
    public void A_stored_sync_key_that_is_not_a_key_is_not_matched_by_something_else_that_is_not(string typed)
    {
        var data = new AppData(_dir);
        data.SaveBackupServer(new BackupServerState { Url = "https://cloud.example", Token = "token", RecoveryCode = "ABCD-EFGH" });

        Assert.Contains("not your Sync key", AppLockSetup.UseSyncKey(data, "", typed));
        Assert.False(AppLock.IsEnabled(_dir));
    }

    [Fact]
    public void The_lock_can_use_the_sync_key_once_it_is_typed_and_follows_a_new_one()
    {
        var data = new AppData(_dir);
        data.SaveSettings(new AppSettings { DisplayName = "Alice" });
        Assert.Contains("Sign in to Yaparr Cloud", AppLockSetup.UseSyncKey(data, "", "anything"));
        string first = RecoveryCode.Generate(), second = RecoveryCode.Generate();
        data.SaveBackupServer(new BackupServerState { RecoveryCode = first });
        Assert.False(AppLockSetup.CanUseSyncKey(data));   // a key without being signed in is not offered
        data.SaveBackupServer(new BackupServerState { Url = "https://cloud.example", Token = "token", RecoveryCode = first });
        Assert.True(AppLockSetup.CanUseSyncKey(data));

        Assert.Contains("not your Sync key", AppLockSetup.UseSyncKey(data, "", second));
        Assert.False(AppLock.IsEnabled(_dir));
        AppLockSetup.UseSyncKey(data, "", first.ToLowerInvariant().Replace("-", " "));
        Assert.True(AppLock.UsesSyncKey(_dir));
        AppLock.Forget(_dir);
        Assert.True(AppLock.TryUnlock(_dir, first.Replace("-", "")));

        data.SaveBackupServer(new BackupServerState { RecoveryCode = second });   // as Replace Sync key does
        AppLock.Forget(_dir);
        Assert.False(AppLock.TryUnlock(_dir, first));
        Assert.True(AppLock.TryUnlock(_dir, second.ToLowerInvariant()));

        Assert.Equal("Passphrase changed.", AppLockSetup.UsePassphrase(data, second, Passphrase, Passphrase));
        Assert.False(AppLock.UsesSyncKey(_dir));
        Assert.Equal("App lock is off.", AppLockSetup.TurnOff(data, Passphrase));
    }

    [Fact]
    public void The_passphrase_can_be_changed()
    {
        var data = new AppData(_dir);
        data.SaveSettings(new AppSettings { DisplayName = "Alice" });
        Assert.Throws<ArgumentException>(() => AppLock.Enable(_dir, "short"));
        AppLock.Enable(_dir, Passphrase);
        Assert.False(AppLock.Change(_dir, "not the passphrase", Other));
        Assert.True(AppLock.Change(_dir, Passphrase, Other));
        AppLock.Forget(_dir);
        Assert.False(AppLock.TryUnlock(_dir, Passphrase));
        Assert.True(AppLock.TryUnlock(_dir, Other));
        Assert.Equal("Alice", data.LoadSettings().DisplayName);
    }
}
