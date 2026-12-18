using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Yaparr.Identity;

/// <summary>Windows opens none of the sealed files in the data folder. They have been left as they are.</summary>
public sealed class SealedFilesUnreadableException() : Exception(
    "Windows cannot open Yaparr's files. This happens after an administrator resets your Windows password, or when the folder was copied from another computer or Windows account.");

/// <summary>
/// Keeps files with keys in them (the identity, private room keys, a VPN configuration) from being read by anything
/// that is not you. On Windows the contents are sealed with DPAPI, so only the same Windows user on the same computer
/// can open them: a stolen copy of the folder, a backup of it or another account on the machine gets nothing. On
/// Linux the same is done with a key kept in the system keyring, and on macOS in the login Keychain, once the app has asked for it
/// (<see cref="StartKeyring"/>); without a keyring the files stay as they are but can only be read by their owner.
/// Files written by earlier versions are plain and are still read; <see cref="Upgrade"/> seals them.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Magic = "YPSEC1"u8.ToArray();
    private static readonly byte[] Entropy = "Yaparr secret file"u8.ToArray();
    private const string TextPrefix = "dpapi:", KeyringTextPrefix = "keyring:";

    public static bool IsSealed(ReadOnlySpan<byte> data) => data.StartsWith(Magic) || KeyringSeal.IsSealed(data);

    private static readonly KeyringSeal? s_linux = OperatingSystem.IsLinux() ? new KeyringSeal(new LibSecretKeyring()) : OperatingSystem.IsMacOS() ? new KeyringSeal(new MacKeychain()) : null;

    // A test's own keyring, seen by that test only, so that the Linux behaviour can be run anywhere.
    internal static readonly AsyncLocal<KeyringSeal?> TestKeyring = new();
    private static KeyringSeal? Keyring => TestKeyring.Value ?? s_linux;

    [SupportedOSPlatformGuard("windows")]
    private static bool Dpapi => OperatingSystem.IsWindows() && TestKeyring.Value == null;

    // Whether what is written now is sealed to this person.
    private static bool Sealing => Dpapi || Keyring?.Protecting == true;

    // The files whose loss would matter, looked at before anything reads them.
    private static readonly string[] StartupNames = ["identity.key", "history.key", "settings.json", "account.json", "backup-server.json"];

    /// <summary>
    /// Gets the protection of the secrets ready; call it before the data folder is read. On Linux this has the keyring protect them from now on (with no
    /// keyring, and nothing sealed yet, the files stay as they were). Throws if the files in <paramref name="directory"/> are sealed and cannot be opened,
    /// <see cref="KeyringUnavailableException"/> on Linux and <see cref="SealedFilesUnreadableException"/> on Windows: going on would set them aside as
    /// damaged and make a new account.
    /// </summary>
    public static void StartKeyring(string directory, Action<string>? log = null)
    {
        CheckWindowsCanOpen(directory);
        if (Keyring is not { } keyring) return;
        var sealedFiles = StartupNames.Select(name => Path.Combine(directory, name)).Where(File.Exists)
            .Select(path => (Name: Path.GetFileName(path), Data: File.ReadAllBytes(path))).Where(f => KeyringSeal.IsSealed(f.Data)).ToList();
        // With files to open there is no going on without the keyring, so a person typing its password is given time. With none, the start is not held up long.
        keyring.Patience = sealedFiles.Count > 0 ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(30);
        foreach (var (name, data) in sealedFiles)
        {
            try { keyring.Open(data); }
            catch (CryptographicException) { throw new KeyringUnavailableException($"The key in the system keyring does not open {name}."); }
        }
        try { keyring.Start(); }
        catch (KeyringUnavailableException ex) { log?.Invoke("the secrets are not protected by the system keyring: " + ex.Message); }
    }

    // After an administrator resets a Windows password, or with a folder brought from another computer or account, DPAPI opens nothing. That is told
    // apart from one damaged file, which is repaired from its copy: the identity is sealed, and not one of the sealed files or their copies opens.
    private static void CheckWindowsCanOpen(string directory)
    {
        if (!Dpapi || File.Exists(Path.Combine(directory, "logout.pending"))) return;   // a profile about to be removed need not open
        bool identitySealed = false;
        foreach (var name in StartupNames.SelectMany(n => new[] { n, n + ".good" }))
        {
            byte[] data;
            try { data = File.ReadAllBytes(Path.Combine(directory, name)); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }   // busy: nothing can be told
            if (!data.AsSpan().StartsWith(Magic)) continue;
            try { Unwrap(data); return; }
            catch (CryptographicException) { identitySealed |= name.StartsWith("identity.key", StringComparison.Ordinal); }
        }
        if (identitySealed) throw new SealedFilesUnreadableException();
    }

    public static byte[] Seal(byte[] plain)
    {
        if (!Dpapi) return Keyring is { Protecting: true } keyring ? keyring.Seal(plain) : plain;
        var blob = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        return [.. Magic, .. blob];
    }

    /// <summary>The contents of a file written by <see cref="Seal"/> or of a plain one. Throws <see cref="CryptographicException"/> for a sealed file this user cannot open.</summary>
    public static byte[] Open(byte[] data)
    {
        var inner = Unwrap(data);
        return AppLock.IsSealed(inner) ? throw new ProfileLockedException() : inner;
    }

    // What is under the Windows protection: the contents, or with an app lock the contents locked.
    private static byte[] Unwrap(byte[] data)
    {
        if (KeyringSeal.IsSealed(data))
            return Keyring is { } keyring ? keyring.Open(data) : throw new CryptographicException("This file was protected by a Linux keyring and cannot be opened here. Restore it from a profile export.");
        if (!IsSealed(data)) return data;
        if (!Dpapi) throw new CryptographicException("This file was protected by Windows and cannot be opened here. Restore it from a profile export.");
        return ProtectedData.Unprotect(data[Magic.Length..], Entropy, DataProtectionScope.CurrentUser);
    }

    public static byte[] ReadAllBytes(string path)
    {
        var inner = Unwrap(File.ReadAllBytes(path));
        if (!AppLock.IsSealed(inner)) return inner;
        return AppLock.KeyFor(path) is { } key ? AppLock.Open(inner, key) : throw new ProfileLockedException();
    }

    public static string ReadAllText(string path) => Encoding.UTF8.GetString(ReadAllBytes(path));

    /// <summary>Writes the file whole or not at all, closed to other users.</summary>
    public static void WriteAllBytes(string path, byte[] plain) =>
        Write(path, AppLock.KeyFor(path) is { } key ? AppLock.Seal(plain, key) : plain);

    private static void Write(string path, byte[] inner)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temp, options))
        {
            stream.Write(Seal(inner));
            // On the disk before it takes the old file's place, so a power cut cannot leave an empty or half-written file behind.
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public static void WriteAllText(string path, string text) => WriteAllBytes(path, Encoding.UTF8.GetBytes(text));

    /// <summary>Brings a file that is not protected as it should be (from an earlier version, or from before the app lock) up to date. Returns false if there was nothing to do.</summary>
    public static bool Upgrade(string path)
    {
        if (!File.Exists(path)) return false;
        byte[]? key;
        try { key = AppLock.KeyFor(path); }
        catch (ProfileLockedException) { return false; }   // left as it is until the lock has been opened
        var data = File.ReadAllBytes(path);
        byte[] inner;
        try { inner = Unwrap(data); }
        catch (KeyringUnavailableException) { return false; }   // and this until the keyring can be asked
        if (key != null && !AppLock.IsSealed(inner)) { Write(path, AppLock.Seal(inner, key)); return true; }
        if (!Sealing || IsSealed(data)) return false;
        Write(path, inner);
        return true;
    }

    /// <summary>Takes the app lock's sealing off a file, leaving the rest of its protection.</summary>
    internal static void Unlocked(string path)
    {
        var inner = Unwrap(File.ReadAllBytes(path));
        if (AppLock.IsSealed(inner) && AppLock.KeyFor(path) is { } key) Write(path, AppLock.Open(inner, key));
    }

    // Names of the files with keys or sign-ins in them, for systems where this class leaves no mark on a file.
    private static readonly string[] Names = ["identity.key", "settings.json", "account.json", "vpn.conf", "history.key", "backup-server.json",
        "push.json", "notifications.json", "jellyfin.json"];

    /// <summary>Whether the lock key opens this file: null when the file is not one the app lock sealed (or cannot be read at all).</summary>
    internal static bool? KeyOpens(string path, byte[] key)
    {
        byte[] inner;
        try { inner = Unwrap(File.ReadAllBytes(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return null; }
        if (!AppLock.IsSealed(inner)) return null;
        try { AppLock.Open(inner, key); return true; }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
    }

    internal static bool IsProtected(string path)
    {
        var name = Path.GetFileName(path);
        foreach (var copy in new[] { ".good", ".damaged", ".unreadable" })
            if (name.EndsWith(copy, StringComparison.OrdinalIgnoreCase)) name = name[..^copy.Length];
        if (Names.Contains(name, StringComparer.OrdinalIgnoreCase) || name.EndsWith(".rekey.dat", StringComparison.OrdinalIgnoreCase)) return true;
        var magic = new byte[Magic.Length];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) == magic.Length && IsSealed(magic);
    }

    /// <summary>A short secret kept inside a text file that people may also edit by hand.</summary>
    public static string SealText(string plain) =>
        Sealing && plain.Length > 0 ? (Dpapi ? TextPrefix : KeyringTextPrefix) + Convert.ToBase64String(Seal(Encoding.UTF8.GetBytes(plain))) : plain;

    /// <summary>The text from <see cref="SealText"/>, or the text itself if it was never sealed. Empty if it cannot be opened by this user.</summary>
    public static string OpenText(string stored)
    {
        var prefix = stored.StartsWith(TextPrefix, StringComparison.Ordinal) ? TextPrefix
            : stored.StartsWith(KeyringTextPrefix, StringComparison.Ordinal) ? KeyringTextPrefix : null;
        if (prefix == null) return stored;
        try { return Encoding.UTF8.GetString(Open(Convert.FromBase64String(stored[prefix.Length..]))); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or KeyringUnavailableException) { return ""; }
    }
}
