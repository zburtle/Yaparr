using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yaparr.Identity;

/// <summary>
/// Where the key that seals Yaparr's secrets is kept on macOS: a generic password in the user's login Keychain, which macOS opens when the user signs in.
/// The same <see cref="KeyringSeal"/> as on Linux does the sealing; this only keeps its key. An item is filed under the service "com.yaparr.Yaparr" and
/// the key's id as the account, and holds the id's eight bytes followed by the 32 of the key.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacKeychain : ISystemKeyring
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Service = "com.yaparr.Yaparr";
    private const int IdLength = 8, KeyLength = 32, ErrSecItemNotFound = -25300, ErrSecDuplicateItem = -25299, Utf8 = 0x08000100;

    // The Keychain is asked at once: it has no password to wait for the way the Linux desktop's keyring may.
    public TimeSpan Patience { private get; set; }

    public KeyringKey? Lookup(string? id)
    {
        var query = NewDictionary();
        nint data = 0;
        try
        {
            Set(query, Constant(Security, "kSecClass"), Constant(Security, "kSecClassGenericPassword"));
            SetText(query, Constant(Security, "kSecAttrService"), Service);
            if (id != null) SetText(query, Constant(Security, "kSecAttrAccount"), id);
            Set(query, Constant(Security, "kSecReturnData"), Constant(CoreFoundation, "kCFBooleanTrue"));
            Set(query, Constant(Security, "kSecMatchLimit"), Constant(Security, "kSecMatchLimitOne"));
            int status = SecItemCopyMatching(query, out data);
            if (status == ErrSecItemNotFound) return null;
            if (status != 0 || data == 0) throw new KeyringUnavailableException($"The macOS Keychain could not be read (error {status}).");
            var bytes = new byte[(int)CFDataGetLength(data)];
            Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, bytes.Length);
            if (bytes.Length != IdLength + KeyLength) throw new KeyringUnavailableException("The Keychain holds something else where Yaparr's key should be.");
            return new KeyringKey(Convert.ToHexString(bytes.AsSpan(0, IdLength)), bytes[IdLength..]);
        }
        finally
        {
            if (data != 0) CFRelease(data);
            CFRelease(query);
        }
    }

    public void Store(KeyringKey key)
    {
        var item = NewDictionary();
        nint value = 0;
        try
        {
            var bytes = new byte[IdLength + KeyLength];
            Convert.FromHexString(key.Id).CopyTo(bytes, 0);
            key.Key.CopyTo(bytes, IdLength);
            value = CFDataCreate(0, bytes, bytes.Length);
            Set(item, Constant(Security, "kSecClass"), Constant(Security, "kSecClassGenericPassword"));
            SetText(item, Constant(Security, "kSecAttrService"), Service);
            SetText(item, Constant(Security, "kSecAttrAccount"), key.Id);
            Set(item, Constant(Security, "kSecValueData"), value);
            int status = SecItemAdd(item, out var result);
            if (result != 0) CFRelease(result);
            // An item under this id is never written over (the interface's rule); the caller makes a new id.
            if (status != 0) throw new KeyringUnavailableException(status == ErrSecDuplicateItem ? "The Keychain already holds a key under this id." : $"The macOS Keychain did not take the key (error {status}).");
        }
        finally
        {
            if (value != 0) CFRelease(value);
            CFRelease(item);
        }
    }

    private static nint NewDictionary() => CFDictionaryCreateMutable(0, 0, Address(CoreFoundation, "kCFTypeDictionaryKeyCallBacks"), Address(CoreFoundation, "kCFTypeDictionaryValueCallBacks"));

    private static void SetText(nint dictionary, nint key, string text)
    {
        var s = CFStringCreateWithCString(0, text, Utf8);
        try { Set(dictionary, key, s); }
        finally { CFRelease(s); }
    }

    private static void Set(nint dictionary, nint key, nint value) => CFDictionarySetValue(dictionary, key, value);

    // The framework's constants are variables that hold a pointer: the address is found by name, and the pointer read from it.
    private static nint Constant(string library, string name) => Marshal.ReadIntPtr(Address(library, name));

    // The two callback tables are structures, whose address is what is passed.
    private static nint Address(string library, string name) => NativeLibrary.GetExport(NativeLibrary.Load(library), name);

    [DllImport(Security)] private static extern int SecItemAdd(nint attributes, out nint result);
    [DllImport(Security)] private static extern int SecItemCopyMatching(nint query, out nint result);
    [DllImport(CoreFoundation)] private static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallBacks, nint valueCallBacks);
    [DllImport(CoreFoundation)] private static extern void CFDictionarySetValue(nint dictionary, nint key, nint value);
    [DllImport(CoreFoundation)] private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, int encoding);
    [DllImport(CoreFoundation)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(CoreFoundation)] private static extern nint CFDataGetLength(nint data);
    [DllImport(CoreFoundation)] private static extern nint CFDataGetBytePtr(nint data);
    [DllImport(CoreFoundation)] private static extern void CFRelease(nint value);
}
