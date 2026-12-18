using Yaparr.Identity;

namespace Yaparr.Tests;

/// <summary>
/// For a test that checks that a secret is kept sealed: Windows seals with its own DPAPI, and the other systems with a key in their keyring, which a test
/// must not use (it would write to the keyring of whoever runs it). Where DPAPI is not there, this gives the test a keyring of its own, in memory.
/// </summary>
internal sealed class SealedForTest : IDisposable
{
    private sealed class InMemory : ISystemKeyring
    {
        private KeyringKey? _key;
        public TimeSpan Patience { get; set; }
        public KeyringKey? Lookup(string? id) => _key != null && (id == null || id == _key.Id) ? _key : null;
        public void Store(KeyringKey key) => _key ??= key;
    }

    public SealedForTest()
    {
        if (OperatingSystem.IsWindows()) return;
        var seal = new KeyringSeal(new InMemory());
        seal.Start();
        SecretStore.TestKeyring.Value = seal;
    }

    public void Dispose() => SecretStore.TestKeyring.Value = null;
}
