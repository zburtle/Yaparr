using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Yaparr.Identity;

/// <summary>A protected file was asked for, or would be written, before the app lock was opened.</summary>
/// <remarks>Deliberately neither an I/O nor a cryptographic error: those are taken to mean a damaged file, which is set aside and replaced.</remarks>
public sealed class ProfileLockedException() : Exception("Yaparr is locked. Enter the passphrase first.");

/// <summary>
/// The app lock: with a passphrase set, everything <see cref="SecretStore"/> writes under the data folder (the identity, room keys, the history key,
/// sign-ins) is encrypted with a key that only the passphrase opens, under the Windows protection there already is. A copy of the folder, or a
/// computer someone else is signed in to, gives nothing without it. There is no way back from a forgotten passphrase.
/// <para><c>applock.json</c> holds a random key, sealed with AES-GCM under a key made from the passphrase with Argon2id, so changing the passphrase
/// rewrites that file only.</para>
/// </summary>
public static class AppLock
{
    public const string FileName = "applock.json";
    public const int MinPassphraseLength = 6;

    /// <summary>Where a phone keeps the key behind its biometric check (see <see cref="ExportKey"/>). Its content means nothing here; turning the lock on or off takes it away.</summary>
    public const string BiometricFileName = "applock-bio.dat";
    private const int KeyLength = 32, SaltLength = 16, NonceLength = 12, TagLength = 16;
    private const int MemoryKiB = 64 * 1024, Passes = 3, Lanes = 2;
    private static readonly byte[] Magic = "YPLOCK1"u8.ToArray();
    private static readonly ConcurrentDictionary<string, byte[]> s_keys = new(PathComparer);

    private static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record LockFile(int V, byte[] Salt, byte[] Nonce, byte[] Wrapped, byte[] Tag, bool Code = false);

    /// <summary>What a person is told before they set a passphrase.</summary>
    public const string Explanation =
        "Yaparr asks for this each time it starts, and your account key, rooms and message history cannot be read from the device's files without it. " +
        "It does not lock Yaparr while it is running. A forgotten passphrase cannot be recovered: you would have to link this device again, or restore a backup.";

    /// <summary>True when the lock opens with the Sync key rather than a passphrase of its own.</summary>
    public static bool UsesSyncKey(string directory) => ReadFile(directory)?.Code == true;

    public static bool IsEnabled(string directory) => File.Exists(Path.Combine(directory, FileName));

    /// <summary>True when a passphrase is set and has not been entered in this process.</summary>
    public static bool IsLocked(string directory) => IsEnabled(directory) && !s_keys.ContainsKey(Full(directory));

    /// <summary>Why a passphrase is not good enough, or null if it is.</summary>
    public static string? CheckPassphrase(string? passphrase) =>
        (passphrase ?? "").Length < MinPassphraseLength
            ? $"The passphrase needs at least {MinPassphraseLength} characters. A few words in a row are much harder to guess than a short code."
            : null;

    /// <summary>Opens the lock for this process. False if the passphrase is wrong (or the lock file is damaged).</summary>
    public static bool TryUnlock(string directory, string passphrase)
    {
        if (ReadKey(directory, passphrase) is not { } key) return false;
        s_keys[Full(directory)] = key;
        return true;
    }

    /// <summary>Sets a passphrase and seals what is already in the folder.</summary>
    public static void Enable(string directory, string passphrase, bool syncKey = false)
    {
        if (IsEnabled(directory)) throw new InvalidOperationException("App lock is already on.");
        if (CheckPassphrase(passphrase) is { } why) throw new ArgumentException(why, nameof(passphrase));
        var key = RandomNumberGenerator.GetBytes(KeyLength);
        RemoveBiometric(directory);   // a new key: what was kept for the old one opens nothing
        Write(directory, passphrase, key, syncKey);
        s_keys[Full(directory)] = key;
        foreach (var path in ProtectedFiles(directory)) SecretStore.Upgrade(path);
    }

    /// <summary>Removes the passphrase. False if the one given is wrong.</summary>
    public static bool Disable(string directory, string passphrase)
    {
        if (!TryUnlock(directory, passphrase)) return false;
        // Opened first and the lock file taken away last: stopped half way, the lock is still there and every file still opens.
        foreach (var path in ProtectedFiles(directory)) SecretStore.Unlocked(path);
        File.Delete(Path.Combine(directory, FileName));
        RemoveBiometric(directory);
        s_keys.TryRemove(Full(directory), out _);
        return true;
    }

    /// <summary>The key that opens the files, while the lock is open: for a phone to keep behind its biometric check, so that this device can be opened without typing. Null when the lock is off or shut. Whoever gets it keeps it as secret as the passphrase.</summary>
    public static byte[]? ExportKey(string directory) => IsEnabled(directory) && s_keys.TryGetValue(Full(directory), out var key) ? (byte[])key.Clone() : null;

    /// <summary>Opens the lock with the key from <see cref="ExportKey"/>. False if it is not the key of this lock (checked against what is locked), so a stale one is only refused.</summary>
    public static bool TryUnlockWithKey(string directory, byte[] key)
    {
        if (!IsEnabled(directory) || key.Length != KeyLength) return false;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in Directory.EnumerateFiles(directory, "*", options))
        {
            if (Path.GetFileName(path) is FileName or BiometricFileName || path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            if (SecretStore.KeyOpens(path, key) is not { } opens) continue;
            if (!opens) return false;
            break;
        }
        s_keys[Full(directory)] = (byte[])key.Clone();
        return true;
    }

    private static void RemoveBiometric(string directory)
    {
        try { File.Delete(Path.Combine(directory, BiometricFileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Changes the passphrase. False if the old one is wrong.</summary>
    public static bool Change(string directory, string old, string passphrase, bool syncKey = false)
    {
        if (CheckPassphrase(passphrase) is { } why) throw new ArgumentException(why, nameof(passphrase));
        if (ReadKey(directory, old) is not { } key) return false;
        Write(directory, passphrase, key, syncKey);
        s_keys[Full(directory)] = key;
        return true;
    }

    /// <summary>The device has a new Sync key: a lock that opens with the Sync key takes the new one. Does nothing to any other.</summary>
    public static void SyncKeyChanged(string directory, string syncKey)
    {
        if (UsesSyncKey(directory) && s_keys.TryGetValue(Full(directory), out var key)) Write(directory, syncKey, key, true);
    }

    /// <summary>Forgets the key, as at the end of the process.</summary>
    internal static void Forget(string directory) => s_keys.TryRemove(Full(directory), out _);

    internal static bool IsSealed(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    /// <summary>The key for a file, or null if no lock covers it. Throws <see cref="ProfileLockedException"/> if one does and is shut.</summary>
    internal static byte[]? KeyFor(string path)
    {
        for (var dir = Path.GetDirectoryName(Full(path)); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (!IsEnabled(dir)) continue;
            return s_keys.TryGetValue(dir, out var key) ? key : throw new ProfileLockedException();
        }
        return null;
    }

    internal static byte[] Seal(byte[] plain, byte[] key)
    {
        var sealedData = new byte[Magic.Length + NonceLength + TagLength + plain.Length];
        Magic.CopyTo(sealedData, 0);
        var nonce = sealedData.AsSpan(Magic.Length, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagLength);
        aes.Encrypt(nonce, plain, sealedData.AsSpan(Magic.Length + NonceLength + TagLength), sealedData.AsSpan(Magic.Length + NonceLength, TagLength));
        return sealedData;
    }

    internal static byte[] Open(byte[] data, byte[] key)
    {
        if (data.Length < Magic.Length + NonceLength + TagLength) throw new CryptographicException("A locked file is cut short.");
        var plain = new byte[data.Length - Magic.Length - NonceLength - TagLength];
        using var aes = new AesGcm(key, TagLength);
        aes.Decrypt(data.AsSpan(Magic.Length, NonceLength), data.AsSpan(Magic.Length + NonceLength + TagLength),
            data.AsSpan(Magic.Length + NonceLength, TagLength), plain);
        return plain;
    }

    // Everything SecretStore wrote, and on systems where its files carry no mark, the ones known by name (with the copies kept of them).
    private static IEnumerable<string> ProtectedFiles(string directory)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in Directory.EnumerateFiles(directory, "*", options).ToList())
            if (Path.GetFileName(path) != FileName && !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && SecretStore.IsProtected(path))
                yield return path;
    }

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static byte[] Derive(string passphrase, byte[] salt)
    {
        var argon = new Argon2BytesGenerator();
        argon.Init(new Argon2Parameters.Builder(Argon2Parameters.Argon2id).WithSalt(salt).WithMemoryAsKB(MemoryKiB).WithIterations(Passes).WithParallelism(Lanes).Build());
        var key = new byte[KeyLength];
        argon.GenerateBytes(Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), key);
        return key;
    }

    private static void Write(string directory, string passphrase, byte[] key, bool syncKey)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var wrapped = new byte[KeyLength];
        var tag = new byte[TagLength];
        using (var aes = new AesGcm(Derive(syncKey ? Canonical(passphrase) : passphrase, salt), TagLength)) aes.Encrypt(nonce, key, wrapped, tag);
        var path = Path.Combine(directory, FileName);
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(new LockFile(1, salt, nonce, wrapped, tag, syncKey)));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    // A Sync key is the same key however it is typed: any case, with or without its dashes.
    private static string Canonical(string syncKey) => new(syncKey.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static LockFile? ReadFile(string directory)
    {
        try
        {
            var file = JsonSerializer.Deserialize<LockFile>(File.ReadAllBytes(Path.Combine(directory, FileName)));
            return file is { V: 1, Salt.Length: SaltLength, Nonce.Length: NonceLength, Wrapped.Length: KeyLength, Tag.Length: TagLength } ? file : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static byte[]? ReadKey(string directory, string passphrase)
    {
        if (ReadFile(directory) is not { } file) return null;
        try
        {
            var key = new byte[KeyLength];
            using var aes = new AesGcm(Derive(file.Code ? Canonical(passphrase ?? "") : passphrase ?? "", file.Salt), TagLength);
            aes.Decrypt(file.Nonce, file.Wrapped, file.Tag, key);
            return key;
        }
        catch (CryptographicException) { return null; }
    }
}
