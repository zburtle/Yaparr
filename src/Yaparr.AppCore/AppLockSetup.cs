using System.Security.Cryptography;
using Yaparr.Identity;

namespace Yaparr.AppCore;

/// <summary>Setting and removing the app lock from the settings screen, the same on every app. Each returns what to tell the person. Slow on purpose: call off the screen's thread.</summary>
public static class AppLockSetup
{
    public const string Wrong = "The current passphrase or Sync key is wrong.";

    /// <summary>True when the lock can use the Sync key: the device is signed in to Yaparr Cloud and has one.</summary>
    public static bool CanUseSyncKey(AppData data) => data.LoadBackupServer() is { SignedIn: true, RecoveryCode.Length: > 0 };

    /// <summary>Turns the lock on, or changes what opens it, to a passphrase of its own (typed twice).</summary>
    public static string UsePassphrase(AppData data, string current, string passphrase, string again)
    {
        if (passphrase != again) return "The two new passphrases differ.";
        if (AppLock.CheckPassphrase(passphrase) is { } why) return why;
        return Set(data, current, passphrase, syncKey: false);
    }

    /// <summary>The same, to the Sync key, which the person types to show that they have it.</summary>
    public static string UseSyncKey(AppData data, string current, string typed)
    {
        if (!CanUseSyncKey(data)) return "Sign in to Yaparr Cloud first: the Sync key can only be used while signed in.";
        var syncKey = data.LoadBackupServer().RecoveryCode;
        // Normalize gives null for what is no key at all, which must not count as two of them being the same.
        if (RecoveryCode.Normalize(typed) is not { } key || key != RecoveryCode.Normalize(syncKey)) return "That is not your Sync key. Show Sync key, under Yaparr Cloud, shows it.";
        return Set(data, current, syncKey, syncKey: true);
    }

    public static string TurnOff(AppData data, string current) =>
        Try(() => AppLock.Disable(data.Directory, current) ? "App lock is off." : Wrong);

    private static string Set(AppData data, string current, string secret, bool syncKey) => Try(() =>
    {
        if (AppLock.IsEnabled(data.Directory))
            return AppLock.Change(data.Directory, current, secret, syncKey) ? (syncKey ? "Yaparr now opens with your Sync key." : "Passphrase changed.") : Wrong;
        AppLock.Enable(data.Directory, secret, syncKey);
        return "App lock is on.";
    });

    private static string Try(Func<string> work)
    {
        try { return work(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { return "That did not work: " + ex.Message; }
    }
}
