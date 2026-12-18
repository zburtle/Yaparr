using System.Runtime.Versioning;
using System.Security.Cryptography;
using Yaparr.Identity;

namespace Yaparr.Tests;

// The real macOS Keychain: a key stored and fetched back. It runs only on macOS and only when YAPARR_MAC_SMOKE=1 is set (the macOS CI job sets it), because it
// writes an item into the login Keychain of whoever runs it; the test removes it again with `security delete-generic-password`.
[Trait(TestTraits.Category, TestTraits.Integration)]
public class MacKeychainSmokeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    [SupportedOSPlatform("macos")]
    public void A_key_is_stored_in_the_keychain_and_found_again()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("YAPARR_MAC_SMOKE") != "1") return;
        var keychain = new MacKeychain();
        var key = new KeyringKey(Convert.ToHexString(RandomNumberGenerator.GetBytes(8)), RandomNumberGenerator.GetBytes(32));
        try
        {
            RunTest(keychain, key);
        }
        finally
        {
            using var remove = System.Diagnostics.Process.Start("/usr/bin/security", ["delete-generic-password", "-s", "com.yaparr.Yaparr", "-a", key.Id]);
            remove?.WaitForExit();
        }
    }

    [SupportedOSPlatform("macos")]
    private void RunTest(MacKeychain keychain, KeyringKey key)
    {
        keychain.Store(key);
        var byId = keychain.Lookup(key.Id);
        Assert.NotNull(byId);
        Assert.Equal(key.Key, byId!.Key);
        Assert.NotNull(keychain.Lookup(null));
        Assert.Null(keychain.Lookup("0000000000000000"));
        Assert.Throws<KeyringUnavailableException>(() => keychain.Store(key));   // never written over
        output.WriteLine("stored and found " + key.Id);
    }
}
