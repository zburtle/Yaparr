using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Yaparr.Identity;

/// <summary>Files are protected by the system keyring, and it cannot be asked for the key.</summary>
/// <remarks>Deliberately neither an I/O nor a cryptographic error: those are taken to mean a damaged file, which is set aside and replaced.</remarks>
public sealed class KeyringUnavailableException(string message) : Exception(message);

/// <summary>A key in the keyring, with the name it is filed under. A sealed file carries the name of its key.</summary>
internal sealed record KeyringKey(string Id, byte[] Key);

/// <summary>Where the key that seals Yaparr's secrets is kept on Linux. Both calls throw <see cref="KeyringUnavailableException"/> when there is no keyring to ask.</summary>
internal interface ISystemKeyring
{
    /// <summary>How long a call waits before giving up: the desktop may be asking for the keyring's password, or may have no way to ask.</summary>
    TimeSpan Patience { set; }

    /// <summary>The key filed under <paramref name="id"/>, or with no id any key of Yaparr's. Null if the keyring shows none, which a locked one may.</summary>
    KeyringKey? Lookup(string? id);

    /// <summary>Adds a key. It never takes the place of one stored under another id.</summary>
    void Store(KeyringKey key);
}

/// <summary>
/// The part of <see cref="SecretStore"/> that does on Linux what DPAPI does on Windows: a random key kept in the system keyring (which the desktop opens
/// when you sign in) seals the secret files with AES-GCM, so a copy of the folder, a backup of it or another account on the computer gets nothing.
/// </summary>
internal sealed class KeyringSeal(ISystemKeyring keyring)
{
    private const int KeyLength = 32, IdLength = 8, NonceLength = 12, TagLength = 16;
    // The same length as SecretStore's Windows mark.
    private static readonly byte[] Magic = "YPKEY1"u8.ToArray();
    /// <summary>Sets how long the keyring is waited for.</summary>
    public TimeSpan Patience { set => keyring.Patience = value; }

    private static readonly int HeaderLength = Magic.Length + IdLength;
    private readonly object _gate = new();
    private readonly Dictionary<string, byte[]> _keys = new();
    private KeyringKey? _current;

    public static bool IsSealed(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    /// <summary>Whether new files are sealed. Off until <see cref="Start"/> has had a key from the keyring.</summary>
    public bool Protecting { get; private set; }

    /// <summary>
    /// Fetches a key, making one if the keyring shows none, and turns sealing on. Throws <see cref="KeyringUnavailableException"/> if that cannot be
    /// done, and sealing stays off.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_current == null && (_current = Lookup(null)) == null)
            {
                // A new id each time: a keyring that was only locked still holds the old key, which must not be written over.
                var made = new KeyringKey(Convert.ToHexString(RandomNumberGenerator.GetBytes(IdLength)), RandomNumberGenerator.GetBytes(KeyLength));
                keyring.Store(made);
                // Read back before anything is sealed with it: a keyring that takes a secret and does not give it back would lose the files.
                _current = Lookup(made.Id) ?? throw new KeyringUnavailableException("The keyring did not keep the key.");
            }
            _keys[_current.Id] = _current.Key;
            Protecting = true;
        }
    }

    public byte[] Seal(byte[] plain)
    {
        var key = _current ?? throw new InvalidOperationException("The keyring has not been opened.");
        var sealedData = new byte[HeaderLength + NonceLength + TagLength + plain.Length];
        Magic.CopyTo(sealedData, 0);
        Convert.FromHexString(key.Id).CopyTo(sealedData, Magic.Length);
        var nonce = sealedData.AsSpan(HeaderLength, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key.Key, TagLength);
        aes.Encrypt(nonce, plain, sealedData.AsSpan(HeaderLength + NonceLength + TagLength), sealedData.AsSpan(HeaderLength + NonceLength, TagLength),
            sealedData.AsSpan(0, HeaderLength));
        return sealedData;
    }

    /// <summary>
    /// What was sealed. Throws <see cref="KeyringUnavailableException"/> if the key cannot be had, and <see cref="CryptographicException"/> if the data was
    /// changed or does not go with the key.
    /// </summary>
    public byte[] Open(byte[] data)
    {
        if (data.Length < HeaderLength + NonceLength + TagLength) throw new CryptographicException("A sealed file is cut short.");
        var id = Convert.ToHexString(data.AsSpan(Magic.Length, IdLength));
        byte[]? key;
        lock (_gate)
            if (!_keys.TryGetValue(id, out key))
            {
                var found = Lookup(id) ?? throw new KeyringUnavailableException("The system keyring is locked, or no longer holds Yaparr's key.");
                _keys[id] = key = found.Key;
                _current ??= found;     // what these files are sealed with is what new ones get
            }
        var plain = new byte[data.Length - HeaderLength - NonceLength - TagLength];
        using var aes = new AesGcm(key, TagLength);
        aes.Decrypt(data.AsSpan(HeaderLength, NonceLength), data.AsSpan(HeaderLength + NonceLength + TagLength),
            data.AsSpan(HeaderLength + NonceLength, TagLength), plain, data.AsSpan(0, HeaderLength));
        return plain;
    }

    private KeyringKey? Lookup(string? id) => keyring.Lookup(id) is not { } key ? null
        : key.Key.Length == KeyLength && key.Id.Length == IdLength * 2 && key.Id.All(char.IsAsciiHexDigit) ? key
        : throw new KeyringUnavailableException("The system keyring holds something else where Yaparr's key should be.");
}

/// <summary>
/// The Secret Service (GNOME Keyring, KWallet) through libsecret. Inside a Flatpak libsecret asks the desktop's secret portal instead, which needs no
/// permission to see anyone else's secrets.
/// </summary>
internal sealed class LibSecretKeyring : ISystemKeyring
{
    private const string Secret = "libsecret-1.so.0", Glib = "libglib-2.0.so.0", Gio = "libgio-2.0.so.0", Gobject = "libgobject-2.0.so.0";
    private const string SchemaName = "com.yaparr.Yaparr", PurposeAttribute = "purpose", Purpose = "secret-files", IdAttribute = "id";

    public TimeSpan Patience { private get; set; } = TimeSpan.FromMinutes(2);

    // The secret is kept as text: the id, a colon and the key.
    public KeyringKey? Lookup(string? id) => Call(id, (schema, attributes, cancel) =>
    {
        var found = secret_password_lookupv_sync(schema, attributes, cancel, out var error);
        Check(error);
        if (found == 0) return null;
        try
        {
            var parts = Marshal.PtrToStringUTF8(found)!.Split(':');
            return parts.Length == 2 ? new KeyringKey(parts[0], Convert.FromBase64String(parts[1]))
                : throw new KeyringUnavailableException("The system keyring holds something else where Yaparr's key should be.");
        }
        catch (FormatException) { throw new KeyringUnavailableException("The system keyring holds something else where Yaparr's key should be."); }
        finally { secret_password_free(found); }
    });

    public void Store(KeyringKey key) => Call<object?>(key.Id, (schema, attributes, cancel) =>
    {
        // A null collection is the one the desktop opens at sign-in.
        var stored = secret_password_storev_sync(schema, attributes, null, "Yaparr: the key to your account's files",
            key.Id + ":" + Convert.ToBase64String(key.Key), cancel, out var error);
        Check(error);
        return stored != 0 ? null : throw new KeyringUnavailableException("The system keyring did not take the key.");
    });

    private T Call<T>(string? id, Func<nint, nint, nint, T> call)
    {
        nint types = 0, attributes = 0, schema = 0, cancel = 0;
        nint purposeName = Marshal.StringToCoTaskMemUTF8(PurposeAttribute), purpose = Marshal.StringToCoTaskMemUTF8(Purpose);
        nint idName = Marshal.StringToCoTaskMemUTF8(IdAttribute), idValue = id == null ? 0 : Marshal.StringToCoTaskMemUTF8(id);
        try
        {
            var glib = NativeLibrary.Load(Glib);
            nint hash = NativeLibrary.GetExport(glib, "g_str_hash"), equal = NativeLibrary.GetExport(glib, "g_str_equal");
            types = g_hash_table_new(hash, equal);
            g_hash_table_insert(types, purposeName, 0);        // 0: the attribute is a string
            g_hash_table_insert(types, idName, 0);
            schema = secret_schema_newv(SchemaName, 0, types);
            attributes = g_hash_table_new(hash, equal);
            g_hash_table_insert(attributes, purposeName, purpose);
            if (idValue != 0) g_hash_table_insert(attributes, idName, idValue);
            cancel = g_cancellable_new();
            using var patience = new CancellationTokenSource(Patience);
            // Disposed before the object is freed below, which waits for a cancel that is under way.
            using var giveUp = patience.Token.Register(() => g_cancellable_cancel(cancel));
            return call(schema, attributes, cancel);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new KeyringUnavailableException("libsecret is not installed.");
        }
        finally
        {
            if (cancel != 0) g_object_unref(cancel);
            if (schema != 0) secret_schema_unref(schema);
            if (attributes != 0) g_hash_table_destroy(attributes);
            if (types != 0) g_hash_table_destroy(types);
            Marshal.FreeCoTaskMem(purposeName);
            Marshal.FreeCoTaskMem(purpose);
            Marshal.FreeCoTaskMem(idName);
            Marshal.FreeCoTaskMem(idValue);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GError
    {
        public uint Domain;
        public int Code;
        public nint Message;
    }

    private static void Check(nint error)
    {
        if (error == 0) return;
        var message = Marshal.PtrToStringUTF8(Marshal.PtrToStructure<GError>(error).Message) ?? "unknown error";
        g_error_free(error);
        throw new KeyringUnavailableException(message);
    }

    [DllImport(Glib)] private static extern nint g_hash_table_new(nint hash, nint equal);
    [DllImport(Glib)] private static extern int g_hash_table_insert(nint table, nint key, nint value);
    [DllImport(Glib)] private static extern void g_hash_table_destroy(nint table);
    [DllImport(Glib)] private static extern void g_error_free(nint error);
    [DllImport(Gio)] private static extern nint g_cancellable_new();
    [DllImport(Gio)] private static extern void g_cancellable_cancel(nint cancellable);
    [DllImport(Gobject)] private static extern void g_object_unref(nint instance);
    [DllImport(Secret)] private static extern nint secret_schema_newv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, nint attributeTypes);
    [DllImport(Secret)] private static extern void secret_schema_unref(nint schema);
    [DllImport(Secret)] private static extern int secret_password_storev_sync(nint schema, nint attributes, [MarshalAs(UnmanagedType.LPUTF8Str)] string? collection,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string label, [MarshalAs(UnmanagedType.LPUTF8Str)] string password, nint cancellable, out nint error);
    [DllImport(Secret)] private static extern nint secret_password_lookupv_sync(nint schema, nint attributes, nint cancellable, out nint error);
    [DllImport(Secret)] private static extern void secret_password_free(nint password);
}
