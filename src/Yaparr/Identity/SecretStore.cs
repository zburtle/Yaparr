using System.Security.Cryptography;
using System.Text;

namespace Yaparr.Identity;

/// <summary>
/// Keeps files with keys in them (the identity, private room keys, a VPN configuration) from being read by anything
/// that is not you. On Windows the contents are sealed with DPAPI, so only the same Windows user on the same computer
/// can open them: a stolen copy of the folder, a backup of it or another account on the machine gets nothing. On
/// Linux and macOS there is no equivalent that works without a password, so the files stay as they are but can only
/// be read by their owner.
/// Files written by earlier versions are plain and are still read; <see cref="Upgrade"/> seals them.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Magic = "YPSEC1"u8.ToArray();
    private static readonly byte[] Entropy = "Yaparr secret file"u8.ToArray();
    private const string TextPrefix = "dpapi:";

    public static bool IsSealed(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    public static byte[] Seal(byte[] plain)
    {
        if (!OperatingSystem.IsWindows()) return plain;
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
        if (!IsSealed(data)) return data;
        if (!OperatingSystem.IsWindows()) throw new CryptographicException("This file was protected by Windows and cannot be opened here. Restore it from a profile export.");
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
        var inner = Unwrap(data);
        if (key != null && !AppLock.IsSealed(inner)) { Write(path, AppLock.Seal(inner, key)); return true; }
        if (!OperatingSystem.IsWindows() || IsSealed(data)) return false;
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
        OperatingSystem.IsWindows() && plain.Length > 0 ? TextPrefix + Convert.ToBase64String(Seal(Encoding.UTF8.GetBytes(plain))) : plain;

    /// <summary>The text from <see cref="SealText"/>, or the text itself if it was never sealed. Empty if it cannot be opened by this user.</summary>
    public static string OpenText(string stored)
    {
        if (!stored.StartsWith(TextPrefix, StringComparison.Ordinal)) return stored;
        try { return Encoding.UTF8.GetString(Open(Convert.FromBase64String(stored[TextPrefix.Length..]))); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return ""; }
    }
}
