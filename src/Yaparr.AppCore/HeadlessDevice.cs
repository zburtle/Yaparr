using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.AppCore;

/// <summary>
/// A device of your account with no window, left on all the time (a Raspberry Pi, a home server, a rented one): it is in the account's rooms and keeps what is said
/// there and in your direct chats, so that your other devices can fetch it however long they were off, and it relays for your friends and your other devices.
/// It has a profile folder of its own, and is linked to the account with a one-time code like any other device (<see cref="LinkAsync"/>).
/// </summary>
public sealed class HeadlessDevice : IDisposable
{
    private readonly AppData _data;
    private readonly AppSettings _settings;
    private readonly Action<string> _log;
    private readonly FileStream _inUse;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly (string Host, int Port)? _publicAddress;
    private readonly PeerIdentity _identity;
    private SettingsPush? _push;
    private Action<AppSettings>? _saved;

    public ChatNode Node { get; }

    /// <summary>True once another of your devices has removed this one from the account.</summary>
    public bool IsRemoved => Node.IsRemovedFromAccount;

    /// <summary>Links the profile in <paramref name="data"/> to your account with a code made on another of your devices. Returns your name.</summary>
    public static async Task<string> LinkAsync(AppData data, string code, Action<string>? log = null, TimeSpan? timeout = null,
        Func<UdpMux, IPeerDiscovery>? discovery = null, TimeSpan? discoveryInterval = null, CancellationToken ct = default)
    {
        using var inUse = Lock(data);
        // Linking writes a new identity: never over one that is there, which may be the only key to an account.
        if (data.HasIdentity) throw new InvalidOperationException($"{data.Directory} already holds a Yaparr profile. Choose another folder, or delete that one if you are sure.");
        var traversal = TraversalOptions.Load(Path.Combine(data.Directory, "network.json"));
        var linked = await LinkClient.LinkAsync(code, meeting => new ChatNodeOptions
        {
            Identity = meeting,
            DisplayName = "linking",
            Traversal = traversal,
            EnableLocalDiscovery = traversal.LocalDiscovery,
            Dht = new Yaparr.Discovery.Dht.DhtOptions { NodeCachePath = Path.Combine(data.Directory, "dht-nodes.txt") },
            DiscoveryFactory = discovery,
            DiscoveryInterval = discoveryInterval ?? TimeSpan.FromSeconds(15),
            MeasureUpload = false,
            FindOwnDevices = false,
            Log = log,
        }, timeout, ct).ConfigureAwait(false);
        using var identity = linked.Identity;
        data.SaveIdentity(identity);
        var settings = data.LoadSettings();
        settings.DisplayName = linked.DisplayName;
        data.SaveSettings(settings);
        return linked.DisplayName;
    }

    /// <summary>The file in the profile folder that a link code can be put in (see <see cref="EnsureLinkedAsync"/>).</summary>
    public const string CodeFile = "link-code.txt";

    /// <summary>
    /// Returns once the profile is linked: at once if it is already, else with the code from <paramref name="code"/> or from <see cref="CodeFile"/> in the folder,
    /// waiting for one to be put there if there is none. A device with no screen or keyboard is given its code this way.
    /// </summary>
    public static async Task EnsureLinkedAsync(AppData data, string? code, Action<string> say, Action<string>? log = null, TimeSpan? poll = null,
        TimeSpan? timeout = null, Func<UdpMux, IPeerDiscovery>? discovery = null, TimeSpan? discoveryInterval = null, CancellationToken ct = default)
    {
        var file = Path.Combine(data.Directory, CodeFile);
        string? refused = null;
        bool asked = false;
        while (!data.HasIdentity)
        {
            ct.ThrowIfCancellationRequested();
            var offered = ReadCode(file) ?? (string.IsNullOrWhiteSpace(code) ? null : code.Trim());
            if (offered != null && offered != refused)
            {
                try
                {
                    say("Looking for the device that made the code. It needs to be on and connected...");
                    var name = await LinkAsync(data, offered, log, timeout, discovery, discoveryInterval, ct).ConfigureAwait(false);
                    Delete(file);
                    say($"Linked: this is now a device of {name}.");
                    return;
                }
                catch (TimeoutException ex) { say(ex.Message + " Trying again."); }
                catch (Exception ex) when (ex is FormatException or CryptographicException)
                {
                    say(ex.Message);
                    refused = offered;
                    Delete(file);
                    asked = false;
                }
            }
            else if (!asked)
            {
                say($"Waiting for a link code. Make one on your computer or phone, then put it in {file}.");
                asked = true;
            }
            await Task.Delay(poll ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
    }

    private static string? ReadCode(string file)
    {
        try { return File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } text ? text : null; }
        catch (IOException) { return null; }
    }

    private static void Delete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Opens a linked profile. Nothing connects until <see cref="StartAsync"/>.</summary>
    public HeadlessDevice(AppData data, Action<string>? log = null, Func<UdpMux, IPeerDiscovery>? discovery = null, TimeSpan? discoveryInterval = null,
        int port = 0, string? publicAddress = null)
    {
        if (publicAddress != null)
        {
            if (!TryReadAddress(publicAddress, out var host, out var publicPort))
                throw new ArgumentException($"The public address \"{publicAddress}\" is not a name or an IPv4 address with a port, such as relay.example.com:41000.");
            _publicAddress = (host, publicPort);
            // What the proxy forwards to; the same number as outside unless another is given.
            if (port == 0) port = publicPort;
        }
        _data = data;
        _log = log ?? (_ => { });
        _inUse = Lock(data);
        try
        {
            if (!data.HasIdentity) throw new InvalidOperationException($"There is no profile in {data.Directory}. Link this device to your account first.");
            _settings = data.LoadSettings();
            _identity = data.LoadOrCreateIdentity();
            var traversal = TraversalOptions.Load(Path.Combine(data.Directory, "network.json"));
            var cipher = HistoryCipher.LoadOrCreate(Path.Combine(data.Directory, "history.key"));
            Node = new ChatNode(new ChatNodeOptions
            {
                DisplayName = _settings.DisplayName ?? "anonymous",
                Identity = _identity,
                TypingIndicators = false,
                RelayForOthers = _settings.RelayForOthers,
                ListenPort = port,
                RelayForFriends = _settings.RelayForFriends,
                BlockedPeers = _settings.BlockedPeers.Select(b => new PeerId(b.Id)).ToList(),
                HistoryCipher = cipher,
                HistoryStore = data.OpenHistoryStore(cipher, _log),
                OwnsHistoryStore = true,
                AccountStatePath = data.AccountStatePath,
                AvatarDirectory = data.AvatarDirectory,
                DirectHistoryDirectory = Path.Combine(data.Directory, "direct"),
                AttachmentDirectory = Path.Combine(data.Directory, "attachments"),
                FilesDirectory = Path.Combine(data.Directory, "files"),
                SoundboardDirectory = Path.Combine(data.Directory, "soundboards"),
                RolesDirectory = Path.Combine(data.Directory, "roles"),
                DeliveryPath = Path.Combine(data.Directory, "delivery.dat"),
                PeerCachePath = Path.Combine(data.Directory, "peers.json"),
                Traversal = traversal,
                EnableLocalDiscovery = traversal.LocalDiscovery,
                Dht = new Yaparr.Discovery.Dht.DhtOptions { NodeCachePath = Path.Combine(data.Directory, "dht-nodes.txt") },
                UploadTestUrl = ChatNodeOptions.CloudflareUploadTest,
                MeasureUpload = discovery == null,
                DiscoveryFactory = discovery,
                DiscoveryInterval = discoveryInterval ?? TimeSpan.FromSeconds(15),
                Log = _log,
            });
        }
        catch
        {
            _inUse.Dispose();
            throw;
        }
    }

    /// <summary>The file in the profile folder that the public address can be put in: see <see cref="TryReadAddress"/>.</summary>
    public const string AddressFile = "address.txt";

    /// <summary>Reads "relay.example.com:41000" or "203.0.113.7:41000": where a proxy takes in UDP for this device.</summary>
    public static bool TryReadAddress(string value, out string host, out int port)
    {
        (host, port) = TurnClient.SplitHostPort(value, 0);
        return port is > 0 and <= 65535 && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4;
    }

    // A name's address can change, so it is looked up again now and then; soon again while it cannot be looked up at all.
    private async Task FollowPublicAddressAsync(string host, int port)
    {
        try
        {
            while (true)
            {
                try
                {
                    var found = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, _cts.Token).ConfigureAwait(false);
                    var endPoint = new IPEndPoint(found.First(), port);
                    if (!endPoint.Equals(Node.PublicEndPoint))
                    {
                        Node.PublicEndPoint = endPoint;
                        _log($"reachable at {host}:{port} ({endPoint}), forwarded to port {Node.LocalPort} here");
                    }
                }
                catch (Exception ex) when (ex is SocketException or InvalidOperationException) { _log($"could not look up {host}: {ex.Message}"); }
                await Task.Delay(TimeSpan.FromMinutes(Node.PublicEndPoint == null ? 1 : 10), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    // One process to a profile: two would be the same device twice.
    private static FileStream Lock(AppData data)
    {
        try { return new FileStream(Path.Combine(data.Directory, "device.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException($"Another Yaparr process is using {data.Directory}."); }
    }

    /// <summary>Goes online, joins the account's rooms and follows what your other devices change.</summary>
    public async Task StartAsync()
    {
        lock (_gate)
        {
            // The settings that are the same on every device, who your friends are among them.
            _push = new SettingsPush(Node);
            if (_push.Seed(_settings)) _data.SaveSettings(_settings);
            _saved = settings => { lock (_gate) _push.Local(settings); };
            _data.SettingsSaved += _saved;
        }
        Node.SettingChanged += (name, value) =>
        {
            lock (_gate)
                if (_push.Remote(_settings, name, value)) Save();
        };
        Node.DisplayNameChanged += name =>
        {
            lock (_gate) { _settings.DisplayName = name; Save(); }
        };
        Node.SyncedRoomChanged += (room, joined) => _ = FollowRoomAsync(room, joined);
        Node.RemovedFromAccount += () => _log(DeviceList.RemovedNotice);
        Node.Start();
        if (_publicAddress is { } given) _ = FollowPublicAddressAsync(given.Host, given.Port);
        foreach (var room in Node.SyncedRooms) await FollowRoomAsync(room, joined: true).ConfigureAwait(false);
        Touch();
        _ = TouchLoopAsync();
    }

    private async Task FollowRoomAsync(SyncedRoom room, bool joined)
    {
        try
        {
            var key = RoomKey.Parse(room.Key);
            // By the room, not the invite: the key may have been replaced since the change was made. Joining a room we are in takes a newer key.
            if (joined) await Node.JoinRoomAsync(key, room.Name, _cts.Token).ConfigureAwait(false);
            else if (Node.Rooms.FirstOrDefault(r => r.RoomId == key.RoomId) is { } left) await left.LeaveAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or IOException or CryptographicException)
        {
            _log($"could not follow a room change from another device: {ex.Message}");
        }
    }

    private void Save()
    {
        try { _data.SaveSettings(_settings); }
        catch (IOException ex) { _log("could not save the settings: " + ex.Message); }
    }

    // On the list of your devices, under this machine's name until it is given another.
    private void Touch()
    {
        lock (_gate)
            if (DeviceList.Touch(_settings, Node.Id.Value, Environment.MachineName, DeviceList.Computer, DateTimeOffset.UtcNow)) Save();
    }

    private async Task TouchLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false)) Touch();
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (_saved != null) _data.SettingsSaved -= _saved;
        Node.Dispose();
        _identity.Dispose();
        _inUse.Dispose();
    }
}
