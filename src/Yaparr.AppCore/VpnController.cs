using System.IO;
using Yaparr.Chat;
using Yaparr.Identity;
using Yaparr.Vpn;

namespace Yaparr.AppCore;

/// <summary>The WireGuard configuration Yaparr's own traffic can go through: kept (sealed) in the app's data, imported, connected, disconnected and removed. Used by both apps.</summary>
public sealed class VpnController
{
    private readonly AppData _data;
    private readonly AppSettings _settings;
    private readonly Func<ChatNode?> _node;

    public VpnController(AppData data, AppSettings settings, Func<ChatNode?> node)
    {
        _data = data;
        _settings = settings;
        _node = node;
    }

    public ChatNode? Node => _node();

    public bool HasConfig => File.Exists(_data.VpnConfigPath);

    public WireGuardConfig? LoadConfig()
    {
        try { return HasConfig ? WireGuardConfig.Parse(SecretStore.ReadAllText(_data.VpnConfigPath)) : null; }
        catch (Exception ex) when (ex is FormatException or IOException or System.Security.Cryptography.CryptographicException) { return null; }
    }

    public WireGuardConfig? LoadConfigIfEnabled() => _settings.VpnEnabled ? LoadConfig() : null;

    public void Import(string path) => ImportText(File.ReadAllText(path));

    /// <summary>Keeps this configuration; throws <see cref="FormatException"/> if it is not one.</summary>
    public void ImportText(string text)
    {
        WireGuardConfig.Parse(text);
        SecretStore.WriteAllText(_data.VpnConfigPath, text);
    }

    public async Task<bool> ConnectAsync()
    {
        var config = LoadConfig() ?? throw new InvalidOperationException("Import a WireGuard configuration first.");
        var node = Node ?? throw new InvalidOperationException("Yaparr is not running.");
        _settings.VpnEnabled = true;
        _data.SaveSettings(_settings);
        return await node.ConnectVpnAsync(config);
    }

    public async Task DisconnectAsync()
    {
        _settings.VpnEnabled = false;
        _data.SaveSettings(_settings);
        if (Node is { } node) await node.DisconnectVpnAsync();
    }

    public async Task RemoveAsync()
    {
        await DisconnectAsync();
        try
        {
            File.Delete(_data.VpnConfigPath);
            File.Delete(_data.VpnConfigPath + ".good");     // the copy kept for repairs holds the same keys
        }
        catch (IOException) { }
    }
}
