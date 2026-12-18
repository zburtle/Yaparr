using Yaparr.Identity;
using Yaparr.Transport;
using Yaparr.Vpn;

namespace Yaparr.Chat;

public enum CheckLevel { Ok, Info, Warning, Problem }

public sealed record CheckItem(CheckLevel Level, string Title, string Detail);

public sealed record NetworkCheckReport(IReadOnlyList<CheckItem> Items)
{
    public CheckLevel Overall => Items.Count == 0 ? CheckLevel.Info : Items.Max(i => i.Level);

    public string Summary => Overall switch
    {
        CheckLevel.Problem => "There is a problem that will stop some people from connecting.",
        CheckLevel.Warning => "Mostly working, but some connections may fail.",
        _ => "Everything looks fine.",
    };
}

/// <summary>
/// How connections end up. The first three are the people reached now; the others count since the node started (connections made
/// each way, connections moved off the shared server onto a member, and standby paths that took over from a lost one).
/// </summary>
public sealed record ConnectionPaths(
    int Direct, int ViaMember, int ViaServer,
    long MadeDirect, long MadeViaMember, long MadeViaServer,
    long MovedOffServer, long StandbyTookOver)
{
    public int Total => Direct + ViaMember + ViaServer;

    /// <summary>Times two strict routers tried to meet by each other's next ports since the node started, and how many of them ended in a direct connection (<c>ChatNode.Punch.cs</c>).</summary>
    public long PortPunchesTried { get; init; }
    public long PortPunchesWorked { get; init; }

    /// <summary>How many of the people reached now are on connections whose keys include ML-KEM.</summary>
    public int PostQuantum { get; init; }

    /// <summary>The paths for a log report: how the people reached now are connected, and how connections were made since the node started.</summary>
    public string Summary() =>
        $"paths: {Describe()}; made since start: {MadeDirect} direct, {MadeViaMember} through members, {MadeViaServer} through the shared server, "
        + $"{MovedOffServer} moved off the server, standby took over {StandbyTookOver}x";

    /// <summary>One sentence for the people reached now, such as "6 directly, 2 through other members, 1 through the shared server".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Direct > 0) parts.Add(Total == Direct ? "all directly" : $"{Direct} directly");
        if (ViaMember > 0) parts.Add($"{ViaMember} through other members");
        if (ViaServer > 0) parts.Add($"{ViaServer} through the shared server");
        return parts.Count == 0 ? "nobody" : string.Join(", ", parts);
    }
}

public enum PeerLink
{
    /// <summary>Not connected and not being retried.</summary>
    Offline,
    /// <summary>Connected straight to the other person.</summary>
    Direct,
    /// <summary>Connected through another member who forwards traffic.</summary>
    Relayed,
    /// <summary>The connection dropped and Yaparr is trying again.</summary>
    Reconnecting,
    /// <summary>Connected, but the last message was not confirmed.</summary>
    NotResponding,
    /// <summary>Connected straight to the shared TURN server's address for them, which carries everything and has limited bandwidth.</summary>
    ViaServer,
}

public sealed partial class ChatNode
{
    private long _lastFoundAt;

    // Why looking at the network failed the last time, when it did (the check then cannot say what the network is like).
    private volatile string? _networkSetupError;

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// What the check says when the probe of the network found nothing: that the internet cannot be reached only when no STUN server answered at all
    /// (one answer is enough to know the address, so that is not it), and that the check itself failed when it did, which says nothing about the
    /// internet. Null when there is nothing of the kind to say.
    /// </summary>
    internal static CheckItem? NoRepliesItem(NatReport nat, bool vpnUp, string? setupError)
    {
        if (nat.Type != NatType.Unknown || nat.PublicEndPoint != null || vpnUp) return null;
        if (setupError != null)
            return new CheckItem(CheckLevel.Warning, "Could not look at the network", "Looking at the network failed here: " + setupError + " That does not mean the internet cannot be reached.");
        return new CheckItem(CheckLevel.Problem, "Cannot reach the internet",
            "No reply from the STUN servers. Check that you are online and that your firewall allows Yaparr to use UDP.");
    }

    /// <summary>
    /// What to tell the person while the Yaparr Cloud gateway is in use (see <see cref="ConnectGatewayAsync"/>), or null when it is not: said the same on the network screens of
    /// both apps and in the connection check.
    /// </summary>
    public static string? GatewayNote(VpnState state) => state switch
    {
        VpnState.Connected => "This network does not let UDP out, so Yaparr Cloud is carrying this device's traffic through your account. That is enough for messages and voice, but not for sharing or watching screens.",
        VpnState.Connecting => "This network does not let UDP out. Connecting to Yaparr Cloud so that messages still work\u2026",
        _ => null,
    };

    /// <summary>How Yaparr currently reaches one person.</summary>
    public PeerLink GetLink(PeerId peer)
    {
        // The id can be a device or a person; a person is reached through whichever of their devices is best connected.
        var state = _peers.TryGetValue(peer, out var exact) ? exact : DevicesOf(peer).OrderBy(s => s.Connection.IsRelayed).FirstOrDefault();
        if (state != null)
        {
            var device = state.Id;
            if (_outbox.Values.Any(o => o.Last is { State: DeliveryState.NotDelivered or DeliveryState.PartlyDelivered }
                                       && (o.DirectPeer == peer || o.DirectPeer == device || (o.Room != null && o.Targets.Contains(device) && !o.Acked.Contains(device)))))
                return PeerLink.NotResponding;
            if (state.Connection.IsRelayed) return PeerLink.Relayed;
            return IsOnSharedServer(state.Connection) ? PeerLink.ViaServer : PeerLink.Direct;
        }
        return _redial.ContainsKey(peer) ? PeerLink.Reconnecting : PeerLink.Offline;
    }

    /// <summary>
    /// Looks at the network again and explains in plain words what works and what does not.
    /// </summary>
    public async Task<NetworkCheckReport> CheckNetworkAsync(CancellationToken ct = default)
    {
        Start();
        await RefreshNetworkAsync(ct).ConfigureAwait(false);
        var items = new List<CheckItem>();
        var status = NetworkStatus;
        var turn = _turnOptions;
        bool vpnUp = VpnState == VpnState.Connected;

        if (!TraversalEnabled)
        {
            items.Add(new(CheckLevel.Info, "Network checks are off", "Port mapping and NAT detection are disabled in network.json."));
        }
        else if (NoRepliesItem(status.Nat, vpnUp, _networkSetupError) is { } none)
        {
            items.Add(none);
        }
        else
        {
            switch (status.Nat.Type)
            {
                case NatType.Open:
                case NatType.EndpointIndependent:
                    items.Add(new(CheckLevel.Ok, "Other people can reach you", status.Nat.Describe()));
                    break;
                case NatType.Symmetric when vpnUp || status.Relay != null || status.Mapping != null:
                    items.Add(new(CheckLevel.Ok, "Your router is strict, but a workaround is active",
                        vpnUp ? "The VPN gives peers a stable address." : status.Relay != null ? "A relay carries your traffic." : "A port mapping is open on your router."));
                    break;
                case NatType.Symmetric:
                    items.Add(new(CheckLevel.Warning, "Your router makes direct connections hard",
                        "It uses a different public address for every destination (symmetric NAT). People on other networks will usually not be able to connect. Turn on the VPN or a TURN relay from the Network menu."));
                    break;
                default:
                    items.Add(new(CheckLevel.Info, "Network type", status.Nat.Describe()));
                    break;
            }

            items.Add(status.Mapping is { Method: "VPN" } forwarded
                ? new(CheckLevel.Ok, "The VPN forwards a port to you", $"Others can connect to port {forwarded.ExternalEndPoint.Port} at the VPN's address.")
                : status.Mapping != null
                ? new(CheckLevel.Ok, "Router port is open", $"{status.Mapping.Method} opened port {status.Mapping.ExternalEndPoint.Port}.")
                : vpnUp
                    ? new(CheckLevel.Info, "No port forwarded by the VPN",
                        "Others cannot connect to you unprompted. With Proton VPN, pick a P2P server and turn NAT-PMP (port forwarding) on when making the configuration.")
                    : new(CheckLevel.Info, "Router port", "Your router did not open a port automatically (UPnP and NAT-PMP are off or unsupported)."));
        }

        if (vpnUp && _tunnel is { } tunnel && tunnel.SilentFor > TimeSpan.FromSeconds(45))
            items.Add(new(CheckLevel.Problem, "The VPN is connected but silent",
                $"Nothing has come back from the VPN server for {(int)tunnel.SilentFor.TotalSeconds} seconds. If another device uses the same WireGuard configuration, only one of them can work at a time. Give each device its own configuration from your VPN provider."));

        if (_discoveries.OfType<Yaparr.Discovery.Dht.DhtDiscovery>().FirstOrDefault() is { } dht && !_rooms.IsEmpty)
        {
            var (queried, answered) = dht.Node.LastLookup;
            if (queried == 0)
                items.Add(new(CheckLevel.Info, "Peer discovery (DHT)", "No lookup has finished yet."));
            else if (answered == 0)
                items.Add(new(CheckLevel.Problem, "Peer discovery cannot reach the network",
                    $"None of {queried} DHT nodes answered. A firewall may be blocking UDP, or replies are not coming back (a shared VPN configuration does this)."));
            else
                items.Add(new(CheckLevel.Ok, "Peer discovery works", $"{answered} of {queried} DHT nodes answered; {dht.Node.KnownNodes} known."));
        }

        if (GatewayState == VpnState.Connected)
            items.Add(new(CheckLevel.Ok, "Yaparr Cloud is acting as your gateway", GatewayNote(VpnState.Connected)!));
        else if (GatewayState == VpnState.Connecting)
            items.Add(new(CheckLevel.Warning, "Connecting to Yaparr Cloud", GatewayNote(VpnState.Connecting)!));

        if (VpnState == VpnState.Connecting)
            items.Add(new(CheckLevel.Warning, "VPN is connecting", "No reply from the VPN server yet. Check the server address and keys."));
        else if (vpnUp)
            items.Add(new(CheckLevel.Ok, "VPN connected", "Yaparr's traffic goes through the VPN. Other apps are not affected."));

        if (turn is { Enabled: true })
            items.Add(status.Relay != null
                ? new(CheckLevel.Ok, "TURN relay active", $"Relay at {status.Relay}.")
                : new(CheckLevel.Warning, "TURN relay is not working",
                    "Yaparr could not get a relay from the server. Check the address, username and password, and that the server is reachable."));

        if (_options.EnableRelaying && !_rooms.IsEmpty && TraversalEnabled)
        {
            var relayed = RelayStats;
            items.Add(!RelayForOthers
                ? new(CheckLevel.Info, "Relaying is off",
                    "You do not pass anything on for others. Turn relaying back on in the network settings unless your internet has a data cap.")
                : IsRelayCapable
                ? new(CheckLevel.Ok, "You help others connect",
                    relayed.ForwardedFrames == 0
                        ? "Your connection is good enough to pass traffic between members of your rooms who cannot reach each other. Nothing needed it yet."
                        : $"You have passed {relayed.ForwardedBytes / 1024} KB between members of your rooms.")
                : new(CheckLevel.Info, "Others relay for you",
                    "Your router is too strict to help other people connect, so you do not relay for anyone."));
        }

        if (!_rooms.IsEmpty)
        {
            int connected = _peers.Count;
            bool foundRecently = _lastFoundAt != 0 && Environment.TickCount64 - _lastFoundAt < 120_000;
            if (connected > 0)
            {
                var paths = GetConnectionPaths();
                items.Add(new(CheckLevel.Ok, $"Connected to {connected} {(connected == 1 ? "person" : "people")}", Capitalise(paths.Describe()) + "."));
                if (paths.ViaServer > 0)
                    items.Add(new(CheckLevel.Info, "Some connections use the shared server",
                        $"{paths.ViaServer} of {paths.Total} connections run through the shared server, whose bandwidth is limited. "
                        + (paths.MovedOffServer > 0 ? $"{paths.MovedOffServer} were moved onto a member since Yaparr started." : "Members take over a connection from it when they can.")));
                else if (paths.MovedOffServer > 0)
                    items.Add(new(CheckLevel.Ok, "Members carry connections for the shared server",
                        $"{paths.MovedOffServer} {(paths.MovedOffServer == 1 ? "connection was" : "connections were")} moved from the shared server onto a member since Yaparr started."));
                items.Add(new(CheckLevel.Info, "Connections since Yaparr started",
                    $"{paths.MadeDirect} direct, {paths.MadeViaMember} through members, {paths.MadeViaServer} through the shared server"
                    + (paths.StandbyTookOver > 0 ? $"; a standby path took over {paths.StandbyTookOver} {(paths.StandbyTookOver == 1 ? "time" : "times")}." : ".")));
            }
            else if (foundRecently)
                items.Add(new(CheckLevel.Warning, "People were found but none connected",
                    "Their addresses were found, but connecting failed. A strict router or firewall on either side is the usual cause."));
            else
                items.Add(new(CheckLevel.Info, "Nobody else found yet",
                    "Discovery found no one in your rooms. Make sure the other person is online and has joined the same room or used the same invite."));
        }

        return new NetworkCheckReport(items);
    }
}
