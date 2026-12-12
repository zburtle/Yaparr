using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Transport;
using Yaparr.Vpn;

namespace Yaparr.AndroidApp;

// The network options the computer has under Settings, Network: a TURN relay (network.json, as on the computer) and a WireGuard VPN for Yaparr's own traffic (VpnController).
public partial class MainView
{
    private VpnController? _vpn;
    private ChatNode? _vpnWatched;
    private bool _vpnBusy;

    private string NetworkFile => Path.Combine(_data.Directory, "network.json");

    private VpnController Vpn => _vpn ??= new VpnController(_data, _settings, () => _session?.Node);

    // Fills the fields from what is saved, when the settings are shown.
    private void LoadNetworkOptions()
    {
        var turn = TraversalOptions.Load(NetworkFile).Turn;
        TurnEnabledCheck.IsChecked = turn?.Enabled ?? false;
        TurnServerBox.Text = turn?.Server ?? "";
        TurnUserBox.Text = turn?.Username ?? "";
        TurnPasswordBox.Text = turn?.Credential ?? "";
        TurnAlwaysCheck.IsChecked = turn?.Always ?? false;
        TurnSay(_session?.Node?.NetworkStatus.Relay is { } relay ? $"Relay active at {relay}." : "");
        if (_session?.Node is { } node && !ReferenceEquals(node, _vpnWatched))
        {
            _vpnWatched = node;
            node.VpnStateChanged += _ => Dispatcher.UIThread.Post(ShowVpn);
        }
        ShowVpn();
    }

    private void TurnSay(string text)
    {
        TurnStatus.Text = text;
        TurnStatus.IsVisible = text.Length > 0;
    }

    private async void TurnSaveClicked(object? sender, RoutedEventArgs e)
    {
        var server = TurnServerBox.Text?.Trim() ?? "";
        bool enabled = TurnEnabledCheck.IsChecked == true;
        if (enabled && server.Length == 0) { TurnSay("Enter the TURN server address, for example turn.example.com:3478."); return; }
        var turn = server.Length == 0 ? null : new TurnOptions
        {
            Server = server,
            Username = TurnUserBox.Text?.Trim() ?? "",
            Credential = TurnPasswordBox.Text ?? "",
            Enabled = enabled,
            Always = TurnAlwaysCheck.IsChecked == true,
        };
        try { TraversalOptions.SaveTurn(NetworkFile, turn); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { TurnSay("Couldn't save: " + ex.Message); return; }
        TurnSay(enabled ? "Connecting to the relay…" : "Saved.");
        try
        {
            if (_session?.Node is { } node) await node.ConfigureTurnAsync(turn);
            if (enabled) TurnSay(_session?.Node?.NetworkStatus.Relay is { } relay ? $"Relay active at {relay}." : "Saved. The relay has not answered; check the address, user name and password.");
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or FormatException or OperationCanceledException) { TurnSay("Couldn't reach the relay: " + ex.Message); }
    }

    // A code made by "Share this relay" (here or on the computer). It only fills the fields: nothing changes until Save.
    private void TurnImportClicked(object? sender, RoutedEventArgs e) =>
        AskText("Paste the relay code you were sent:", "", code =>
        {
            if (!RelayShare.TryParse(code, out var turn) || turn == null) { TurnSay("That is not a relay code."); return; }
            TurnEnabledCheck.IsChecked = true;
            TurnServerBox.Text = turn.Server;
            TurnUserBox.Text = turn.Username;
            TurnPasswordBox.Text = turn.Credential;
            TurnSay("Filled in. Press Save relay to use it.");
        }, maxLength: 4000);

    private void TurnShareClicked(object? sender, RoutedEventArgs e)
    {
        var server = TurnServerBox.Text?.Trim() ?? "";
        if (server.Length == 0) { TurnSay("Enter the TURN server address first."); return; }
        Ask("The code holds this relay's address, user name and password. Anyone who has it can use your relay, and the bandwidth is yours, so send it only to people you trust, by a private route.",
            "Copy the code", async () =>
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) { TurnSay("Could not reach the clipboard."); return; }
                await clipboard.SetTextAsync(RelayShare.Create(new TurnOptions { Server = server, Username = TurnUserBox.Text?.Trim() ?? "", Credential = TurnPasswordBox.Text ?? "" }));
                TurnSay("Copied.");
            });
    }

    private void ShowVpn()
    {
        var config = Vpn.LoadConfig();
        var state = _session?.Node?.VpnState ?? VpnState.Disconnected;
        var saved = config == null
            ? (Vpn.HasConfig ? "The saved configuration could not be read. Import it again." : "No configuration imported.")
            : $"Server: {config.Endpoint}. Your VPN address: {config.Address}.";
        VpnText.Text = saved + "\n" + state switch
        {
            VpnState.Connected => "Connected. Yaparr's traffic is going through the VPN.",
            VpnState.Connecting => "Connecting…",
            _ => "Not connected.",
        };
        VpnToggleButton.Content = state == VpnState.Disconnected ? "Connect" : "Disconnect";
        VpnToggleButton.IsEnabled = !_vpnBusy && config != null && _session?.Node != null;
        VpnImportButton.IsEnabled = !_vpnBusy;
        VpnRemoveButton.IsVisible = Vpn.HasConfig;
        VpnRemoveButton.IsEnabled = !_vpnBusy;
    }

    private async void VpnImportClicked(object? sender, RoutedEventArgs e)
    {
        if (MainActivity.Instance is not { } activity || await activity.PickFileAsync("*/*") is not { } path) return;
        try
        {
            if (new FileInfo(path).Length > 64 * 1024) throw new FormatException("That file is too big to be a WireGuard configuration.");
            Vpn.Import(path);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException) { ListStatus.Text = ex.Message; VpnText.Text = ex.Message; return; }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }   // the copy the chooser made holds the private key
        }
        ShowVpn();
    }

    private async void VpnToggleClicked(object? sender, RoutedEventArgs e) => await RunVpnAsync(async () =>
    {
        if ((_session?.Node?.VpnState ?? VpnState.Disconnected) != VpnState.Disconnected) { await Vpn.DisconnectAsync(); return null; }
        return await Vpn.ConnectAsync() ? null : "The VPN server did not answer. Yaparr will keep trying; check the server address and keys in the configuration.";
    });

    private void VpnRemoveClicked(object? sender, RoutedEventArgs e) =>
        Ask("Remove the saved VPN configuration?", "Remove", () => RunVpnAsync(async () => { await Vpn.RemoveAsync(); return null; }));

    private async Task RunVpnAsync(Func<Task<string?>> action)
    {
        _vpnBusy = true;
        ShowVpn();
        string? problem = null;
        try { problem = await action(); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or FormatException or IOException) { problem = ex.Message; }
        _vpnBusy = false;
        ShowVpn();
        if (problem != null) VpnText.Text += "\n" + problem;
    }
}
