using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Yaparr.Discovery;
using Yaparr.Discovery.Dht;
using Yaparr.Identity;
using Yaparr.Transport;
using Yaparr.Vpn;

namespace Yaparr.Chat;

public sealed class ChatNodeOptions
{
    public string DisplayName { get; init; } = "anonymous";

    public PeerIdentity? Identity { get; init; }

    public int ListenPort { get; init; }

    public Func<UdpMux, IPeerDiscovery>? DiscoveryFactory { get; init; }

    public bool EnableLocalDiscovery { get; init; } = true;

    /// <summary>Addresses to publish in our DHT address record besides the ones found automatically, for example a port you forwarded by hand.</summary>
    public IReadOnlyList<IPEndPoint> AdvertisedEndPoints { get; init; } = Array.Empty<IPEndPoint>();

    public DhtOptions Dht { get; init; } = new();
    public PeerNetworkOptions Network { get; init; } = new();

    public TraversalOptions Traversal { get; init; } = new();

    public WireGuardConfig? Vpn { get; init; }
    /// <summary>For tests: look at the network although discovery is a stand-in.</summary>
    internal bool TraversalForTests { get; init; }

    public TimeSpan DiscoveryInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often a room's place is announced again while nobody else is in it (with company it is announced on every search).</summary>
    public TimeSpan AloneAnnounceInterval { get; init; } = TimeSpan.FromMinutes(3);

    public bool EnableRelaying { get; init; } = true;

    /// <summary>Two members behind strict routers who are connected through a member try to meet directly, by sending to the ports each other's routers will give next (<c>ChatNode.Punch.cs</c>).</summary>
    public bool PunchPorts { get; init; } = true;

    /// <summary>
    /// Whether this node passes things on for others: relays connections between members who cannot reach each other, and passes streams on
    /// further down their tree. Off, it still connects through other people's relays itself. Can be changed while running
    /// (<see cref="ChatNode.RelayForOthers"/>).
    /// </summary>
    public bool RelayForOthers { get; init; } = true;

    /// <summary>Whether this node starts out relaying for its friends, whoever they are talking to (<see cref="ChatNode.RelayForFriends"/>).</summary>
    public bool RelayForFriends { get; init; } = true;

    /// <summary>
    /// Look for the other devices of this account on its topic and connect to them, so that devices with no room in common (a phone
    /// just linked with a QR code) still meet and share the account's settings. On by default; a test that counts the addresses a
    /// search contacts turns it off, so that its own search is the only one.
    /// </summary>
    public bool FindOwnDevices { get; init; } = true;

    /// <summary>People blocked in an earlier run. <see cref="ChatNode.Block"/> and <see cref="ChatNode.BlockChanged"/> keep the list up to date.</summary>
    public IReadOnlyCollection<PeerId> BlockedPeers { get; init; } = Array.Empty<PeerId>();

    /// <summary>
    /// Where your name, blocks and rooms are kept for your other devices (see <see cref="ChatNode.SyncedRoomChanged"/>).
    /// Without a file they are only remembered while the app runs.
    /// </summary>
    public string? AccountStatePath { get; init; }

    /// <summary>Where profile pictures (yours and those you have seen) are kept between runs. Without it they are only remembered while the app runs.</summary>
    public string? AvatarDirectory { get; init; }

    /// <summary>Settings to start with, for example those that came with a device being linked.</summary>
    public IReadOnlyList<AccountEntry> AccountEntries { get; init; } = Array.Empty<AccountEntry>();

    /// <summary>How many other members a viewer passes a stream on to, when its connection can relay. Zero for one that cannot.</summary>
    public int MediaFanout { get; init; } = 3;

    /// <summary>
    /// Streams that need more than this many kilobits per second are not carried over the shared TURN server, whose
    /// bandwidth is limited. A member who can only reach the tree through it cannot watch them. Voice is well below it.
    /// </summary>
    public int MaxMeteredStreamKbps { get; init; } = 128;

    /// <summary>How many members the sharer of a stream sends to itself.</summary>
    public int MediaRootFanout { get; init; } = 3;

    /// <summary>The most this node forwards for others, in bytes per second (the default is about 3 Mbit/s).</summary>
    public int MediaBytesPerSecond { get; init; } = 384 * 1024;

    /// <summary>How often the root of a stream says it is still there. A stream not heard from for three intervals is gone.</summary>
    public TimeSpan MediaAnnounceInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The same for the tree of a voice channel, which is announced much more often: when its root disappears without a goodbye (a crash, a
    /// lost connection), everyone else only finds out when its announcements stop, and a call cannot wait half a minute for a new root.
    /// </summary>
    public TimeSpan VoiceAnnounceInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether to measure how much this device can send, by uploading to <see cref="UploadTestUrl"/> or, failing that, by sending a short burst of
    /// packets to a peer now and then, and size what it passes on for other members from the result. Until it has been measured the fixed numbers (<see cref="MediaFanout"/>, <see cref="MediaBytesPerSecond"/>) are used.
    /// </summary>
    public bool MeasureUpload { get; init; } = true;

    /// <summary>Cloudflare's speed test, which the apps measure against.</summary>
    public static readonly Uri CloudflareUploadTest = new("https://speed.cloudflare.com/__up");

    /// <summary>
    /// A speed test server to measure the upload against first (it takes a POST of up to 10 MB and answers): usually closer to the truth than a
    /// test against a member, which can be no faster than that member's download, and there when no member is. Members are asked when it is unset,
    /// cannot be reached, or while this node's own VPN or gateway is on (a web upload would go round it) or a call or stream is on.
    /// </summary>
    public Uri? UploadTestUrl { get; init; }

    /// <summary>How often the upload is measured again after <see cref="UploadTestUrl"/> has answered; it moves a few megabytes each time.</summary>
    public TimeSpan UploadTestInterval { get; init; } = TimeSpan.FromHours(6);

    /// <summary>How long after starting the first measurement is made, so it does not compete with finding people.</summary>
    public TimeSpan SpeedProbeDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the measurement is made again once there is one.</summary>
    public TimeSpan SpeedProbeInterval { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>How soon to try again when there is no measurement yet (no peer to test against, say).</summary>
    public TimeSpan SpeedProbeRetry { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The least time between two tests that one peer may ask of this device.</summary>
    public TimeSpan SpeedTestMinGap { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Test against peers on the same network as well; a peer next door is far quicker than the internet, so this is for tests only.</summary>
    public bool SpeedProbeLocalPeers { get; init; }

    /// <summary>How long a neighbour in a stream's tree can be silent before it is given up on and another is found.</summary>
    /// <summary>How long a parent or child of a stream may stay silent before it is given up. Pings go out four times in this time.</summary>
    public TimeSpan MediaEdgeTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How often the sharer of a stream asks a few members who they sit under, to check what the reports up the tree told it.</summary>
    public TimeSpan MediaAuditInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A voice channel with this many people (counting you) or more stops using a connection between every pair and
    /// passes the audio along a tree instead.
    /// </summary>
    public int VoiceTreeThreshold { get; init; } = 9;

    /// <summary>How many members the root of a voice tree sends to directly.</summary>
    public int VoiceRootFanout { get; init; } = 6;

    /// <summary>
    /// When a voice tree is wanted and none exists, the member who sorts first by id starts it, the next one waits this
    /// long, the one after twice as long, and so on, so that only one starts.
    /// </summary>
    public TimeSpan VoiceTreeRankDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan RelayFallbackDelay { get; init; } = TimeSpan.FromSeconds(8);

    public int TargetConnections { get; init; } = 8;

    public int MaxConnections { get; init; } = 12;

    public int IntroductionsPerJoin { get; init; } = 3;

    public TimeSpan MaintenanceInterval { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan ShuffleInterval { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan PresenceInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often your place in a voice channel is announced again. Someone who stops announcing drops out after three intervals.</summary>
    public TimeSpan VoiceInterval { get; init; } = TimeSpan.FromSeconds(10);

    public bool SyncHistory { get; init; } = true;

    /// <summary>Whether typing indicators are sent and shown at the start (see <see cref="ChatNode.TypingIndicators"/>, which can be changed later).</summary>
    public bool TypingIndicators { get; init; } = true;

    /// <summary>
    /// How often, while the Yaparr Cloud gateway is carrying the traffic, the node asks whether UDP gets out of the network by itself again (30 s). Two answers in a row let the gateway go,
    /// so it is off within about a minute of the network allowing UDP (a block lifted, or a move to another network that the system did not report).
    /// </summary>
    public TimeSpan GatewayProbeInterval { get; init; } = TimeSpan.FromSeconds(30);

    public IChatHistoryStore? HistoryStore { get; init; }

    /// <summary>The node disposes <see cref="HistoryStore"/> when it is disposed itself (for a store made for this node alone; an app that keeps one open across nodes leaves this off).</summary>
    public bool OwnsHistoryStore { get; init; }

    public int MaxHistoryMessages { get; init; } = 500;

    /// <summary>Where pictures and GIFs from messages are kept. Without a folder they are only kept in memory.</summary>
    public string? AttachmentDirectory { get; init; }

    /// <summary>Where file sharing keeps its records and the parts of files that are being downloaded (see <c>docs/file-sharing.md</c>). Without a folder files cannot be shared or downloaded.</summary>
    public string? FilesDirectory { get; init; }

    /// <summary>
    /// Opens a file that is shared by something other than a path (the phone's file chooser hands over addresses like <c>content://…</c>), or null if it cannot be opened now. Paths
    /// are opened as files without it. Used when sharing and whenever a piece is read, so the address has to stay readable (the phone app asks Android to keep the permission).
    /// </summary>
    public Func<string, Stream?>? OpenSharedFile { get; init; }

    /// <summary>
    /// Copies a finished download to a place the person chose that is not a path (the phone's "save as" hands over an address like <c>content://…</c>): given that address and the path of
    /// the finished file, returns whether it was written. The address is then where the file is kept and shared from, so <see cref="OpenSharedFile"/> has to be able to read it.
    /// Without this a download is always kept at the path it was started with.
    /// </summary>
    public Func<string, string, bool>? SaveReceivedFile { get; init; }

    /// <summary>The most this device sends of shared files, in bytes a second, over all of them; 0 for no limit.</summary>
    public long FileBytesPerSecond { get; init; }

    /// <summary>Where each room's soundboard list is kept. Without a folder it is only kept in memory (the sounds themselves go with the pictures).</summary>
    public string? SoundboardDirectory { get; init; }

    /// <summary>Where each room's list of admins is kept. Without a folder it is only kept in memory and comes back from other members.</summary>
    public string? RolesDirectory { get; init; }

    /// <summary>The shortest time between two sounds from the same person that are played; sounds sooner than that are dropped.</summary>
    public TimeSpan SoundboardMinInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Files up to this size are downloaded without asking.</summary>
    public long MaxAutoFetchBytes { get; init; } = Attachment.MaxBytes;

    /// <summary>The same limit while the traffic goes through our TURN relay, whose bandwidth is shared and limited.</summary>
    public long MaxMeteredAutoFetchBytes { get; init; } = 1024 * 1024;

    public TimeSpan MaxHistoryAge { get; init; } = TimeSpan.FromDays(7);

    /// <summary>A file for what became of your own messages, so that it can be told after a restart. It is kept as long as <see cref="MaxHistoryAge"/>. Null keeps it for this run only, while a message is tracked.</summary>
    public string? DeliveryPath { get; init; }

    /// <summary>File where recently seen room members are remembered, so a restart can dial them directly. Null disables it.</summary>
    public string? PeerCachePath { get; init; }

    /// <summary>File where the wake addresses of people in our rooms are kept (see <see cref="WakeAddress"/>). Null keeps them only until the program ends.</summary>
    public string? WakePeersPath { get; init; }

    /// <summary>
    /// Asks for someone's phone to be woken at a wake address, and says what came of it. Null (the default) never asks. The program decides how: Yaparr's apps
    /// send the request to the push service named in the address.
    /// </summary>
    public Func<string, Task<WakeResult>>? WakePeer { get; init; }

    /// <summary>The least time between two wake-ups asked of the same address (3 minutes).</summary>
    public TimeSpan WakeCooldown { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Where the learned clock differences between people are kept, so history stays in order after a restart.</summary>
    public string? ClockOffsetsPath { get; init; }

    /// <summary>How long to wait for a recipient to confirm a message before reporting it as not delivered.</summary>
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long an unconfirmed message is kept for re-sending when its recipient reconnects.</summary>
    public TimeSpan ResendWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Where direct messages are kept, so your devices can give each other the ones they missed. Without a folder they are only kept while the app runs.</summary>
    public string? DirectHistoryDirectory { get; init; }

    /// <summary>Encrypts the direct message files and the pictures and sounds. Without one they are stored as they are.</summary>
    public HistoryCipher? HistoryCipher { get; init; }

    /// <summary>How much any one peer may send before the excess is dropped.</summary>
    public PeerLimits Limits { get; init; } = new();

    public Action<string>? Log { get; init; }
}

public sealed partial class ChatNode : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // For what goes between nodes: base64 keys and signatures are large, and the web default writes every '+' in them as six characters. Any
    // version reads either.
    private static readonly JsonSerializerOptions WireJson = new(Json) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal sealed class PeerState
    {
        private readonly object _gate = new();
        private HashSet<string> _rooms = new();

        private PeerConnection _connection;
        private readonly List<byte[]> _otherSessions = new();

        public PeerState(PeerConnection connection) => _connection = connection;

        /// <summary>The connection we send on. It can change to a standby path without the person being lost.</summary>
        public PeerConnection Connection
        {
            get => Volatile.Read(ref _connection);
            set => Volatile.Write(ref _connection, value);
        }

        /// <summary>
        /// Room references are worked out from the connection's session, and what the other side sends may come in on
        /// a standby path (a different session) for a moment, so references from the recent ones are understood too.
        /// </summary>
        public void KnowSession(byte[]? session)
        {
            if (session == null) return;
            lock (_gate)
            {
                if (_otherSessions.Any(s => s.AsSpan().SequenceEqual(session))) return;
                _otherSessions.Add(session);
                if (_otherSessions.Count > 4) _otherSessions.RemoveAt(0);
            }
        }

        public List<byte[]> Sessions()
        {
            var all = new List<byte[]>();
            if (Connection.SessionId is { } current) all.Add(current);
            lock (_gate) all.AddRange(_otherSessions);
            return all;
        }
        public long HistoryExpectedUntil;
        /// <summary>The session of the connection that has had its post-quantum proof (one to a connection).</summary>
        public volatile byte[]? PqSession;
        public volatile PostQuantumIdentity PostQuantumIdentity;
        public volatile bool TakesContentPq;
        public volatile bool TakesVoiceBeats;
        public volatile bool TakesCompressed;
        public volatile bool TakesVoicePairs;

        private TokenBucket? _voice;
        /// <summary>Set once voice packets over the limit have been logged.</summary>
        public bool VoiceOverLogged;
        public TokenBucket Voice(PeerLimits limits) =>
            Volatile.Read(ref _voice) ?? Interlocked.CompareExchange(ref _voice, new TokenBucket(limits.VoiceBurst, limits.VoicePerSecond), null) ?? _voice!;

        private PeerRate? _rate;
        public PeerRate Rate(PeerLimits limits) =>
            Volatile.Read(ref _rate) ?? Interlocked.CompareExchange(ref _rate, new PeerRate(limits), null) ?? _rate!;

        private readonly Dictionary<string, long> _lastServed = new();
        public bool TryStartServing(string roomKey)
        {
            lock (_gate)
            {
                long now = Environment.TickCount64;
                if (_lastServed.TryGetValue(roomKey, out var last) && now - last < 5000) return false;
                _lastServed[roomKey] = now;
                return true;
            }
        }
        private readonly Dictionary<string, long> _lastWanted = new();
        public bool TryStartWanting(string roomKey)
        {
            lock (_gate)
            {
                long now = Environment.TickCount64;
                if (_lastWanted.TryGetValue(roomKey, out var last) && now - last < 2000) return false;
                _lastWanted[roomKey] = now;
                return true;
            }
        }
        public string? Name { get; set; }
        /// <summary>Where this person can be woken, when they said (a wake address).</summary>
        public volatile string? WakeUrl;

        /// <summary>What this device of ours says it is showing, and when it said so (see <c>SetViewing</c>). Only set for another device of our own account.</summary>
        public volatile ViewTarget? Viewing;
        public long ViewingAt;

        /// <summary>This device says it can show its call to another of our devices (companion mode). False for older versions, which never say.</summary>
        public volatile bool Companion;

        /// <summary>This device says it takes orders for its call from another of our devices. False for older versions.</summary>
        public volatile bool Controllable;

        private long _commandWindow, _talkWindow;
        private int _commandCount, _talkCount;

        /// <summary>
        /// Whether one more order from this sibling is within the limit in five seconds. Holding push-to-talk says itself again every half second, so it counts apart from
        /// the other orders (<paramref name="talk"/>), which a person gives by hand.
        /// </summary>
        public bool AdmitCommand(int limit, bool talk = false)
        {
            lock (_gate)
            {
                long now = Environment.TickCount64;
                if (talk)
                {
                    if (now - _talkWindow >= 5_000) { _talkWindow = now; _talkCount = 0; }
                    return ++_talkCount <= limit;
                }
                if (now - _commandWindow >= 5_000) { _commandWindow = now; _commandCount = 0; }
                return ++_commandCount <= limit;
            }
        }

        /// <summary>Rooms (by key) this sibling asked to watch our call in, and when it last asked. Only for a sibling.</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> WatchingOurCall = new();

        /// <summary>What this sibling last showed us of the call it is in, by room key. Only for a sibling.</summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, CallFeed> CallFeeds = new();
        public volatile int Degree;
        /// <summary>Whether this peer relays for others: null until it says (older versions never do).</summary>
        private volatile int _canRelay;
        public bool? CanRelay
        {
            get => _canRelay switch { 1 => true, 2 => false, _ => null };
            set => _canRelay = value == null ? 0 : value.Value ? 1 : 2;
        }
        /// <summary>This peer said its router gives a new port for every destination (see <see cref="Wire.Sym"/>).</summary>
        public volatile bool StrictRouter;
        public PeerId Id => Connection.RemoteId!.Value;
        public PeerId AccountId => Connection.RemoteAccount ?? Id;
        public PeerInfo Info => new(Id, Name ?? Id.Short, Connection.RemoteEndPoint, Connection.IsRelayed, AccountId) { IsPostQuantum = Connection.IsPostQuantum, PostQuantumIdentity = PostQuantumIdentity };

        private readonly Dictionary<string, Dictionary<string, string>> _links = new();
        // When each post-quantum key last went to this peer beside a voice state (see TakeKeyForVoice).
        private readonly Dictionary<string, long> _voiceKeysSent = new();

        /// <summary>Whether a key has to go along again, noting that it does: not if it went over this connection less than <paramref name="againAfterMs"/> ago.</summary>
        public bool TakeKeyForVoice(string hash, long now, long againAfterMs)
        {
            lock (_gate)
            {
                if (_voiceKeysSent.TryGetValue(hash, out var sent) && now - sent < againAfterMs) return false;
                _voiceKeysSent[hash] = now;
                return true;
            }
        }
        private readonly Dictionary<string, HashSet<string>> _beatLinks = new(), _pairLinks = new();
        public void SetLinks(string roomKey, Dictionary<string, string> links, HashSet<string>? takeBeats = null, HashSet<string>? takePairs = null) { lock (_gate) { _links[roomKey] = links; _beatLinks[roomKey] = takeBeats ?? new(); _pairLinks[roomKey] = takePairs ?? new(); } }
        public void ClearLinks(string roomKey) { lock (_gate) { _links.Remove(roomKey); _beatLinks.Remove(roomKey); _pairLinks.Remove(roomKey); } }
        public bool LinkTakesVoicePairs(string roomKey, string id) { lock (_gate) return _pairLinks.TryGetValue(roomKey, out var l) && l.Contains(id); }
        public bool LinkTakesVoiceBeats(string roomKey, string id) { lock (_gate) return _beatLinks.TryGetValue(roomKey, out var l) && l.Contains(id); }
        public Dictionary<string, string> Links(string roomKey)
        {
            lock (_gate) return _links.TryGetValue(roomKey, out var l) ? new Dictionary<string, string>(l) : new();
        }

        public bool Declares(string reference) { lock (_gate) return _rooms.Contains(reference); }
        public void SetRooms(IEnumerable<string> rooms) { lock (_gate) _rooms = new HashSet<string>(rooms); }
        public bool AddRoom(string key) { lock (_gate) return _rooms.Add(key); }
        public bool RemoveRoom(string key) { lock (_gate) return _rooms.Remove(key); }
    }

    private readonly ChatNodeOptions _options;
    private readonly PeerIdentity _identity;
    private volatile string _displayName;
    private readonly bool _ownsIdentity;
    private readonly UdpMux _mux;
    private readonly List<IPeerDiscovery> _discoveries;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<PeerId, PeerState> _peers = new();
    private readonly ConcurrentDictionary<string, ChatRoom> _rooms = new();
    private readonly ConcurrentDictionary<PeerId, DirectChat> _directChats = new();
    private readonly ConcurrentDictionary<PeerId, ConcurrentDictionary<PeerId, byte>> _introducedVia = new();
    private readonly ConcurrentDictionary<PeerId, byte> _relayPending = new();
    private readonly ConcurrentDictionary<PeerId, byte> _relayPendingNow = new();
    private readonly ConcurrentDictionary<string, RoomHistory> _histories = new();
    private readonly ConcurrentDictionary<string, Candidate> _candidates = new();
    private readonly ConcurrentDictionary<string, long> _backoff = new();
    private readonly ConcurrentDictionary<string, byte> _pinned = new();
    private readonly ConcurrentDictionary<string, Outgoing> _outbox = new();
    private readonly ConcurrentDictionary<string, long> _seenDirect = new();
    private readonly ConcurrentDictionary<PeerId, Redial> _redial = new();
    private PeerCache _peerCache = null!;
    private ClockOffsets _clocks = null!;
    private bool _started;
    private PortMapper? _mapper;
    private TunnelPortMapper? _forwarding;
    private TurnClient? _turn;
    private TurnOptions? _turnOptions;
    private WireGuardTunnel? _tunnel;
    private GatewayTunnel? _gateway;
    private CancellationTokenSource? _gatewayWatch;
    private readonly SemaphoreSlim _networkGate = new(1, 1);

    private const int MinDegree = 2;
    private const int MaxCandidates = 512;

    // Discovery results come from anyone (an address can be announced for a room it does not belong to), so the
    // number of first-contact packets we send is limited: no more than DialBudget new dials per DialWindowMs, with
    // the first DialImmediately dials of a top-up go out at once (small rooms connect without delay) and the rest are spread out by DialStaggerMs.
    private const int DialBudget = 24;
    private const long DialWindowMs = 30_000;
    private const int DialStaggerMs = 250;
    private const int DialImmediately = 3;
    private const int MaxDirectDials = 16;
    private readonly Queue<long> _dialTimes = new();
    private readonly ConcurrentDictionary<string, long> _directDialed = new();
    private static readonly long BackoffMs = 60_000;
    private long RedialMs => (long)Math.Max(500, _options.DiscoveryInterval.TotalMilliseconds);

    private sealed class Redial
    {
        public Redial(IPEndPoint endPoint) => EndPoint = endPoint;
        public IPEndPoint EndPoint { get; set; }
        public int Attempts;
        public long Next;
        /// <summary>Someone we only need when we have too few connections: not a friend. Left alone while we have as many as we aim for.</summary>
        public bool Optional;
    }

    private sealed class Candidate
    {
        public Candidate(IPEndPoint endPoint) => EndPoint = endPoint;
        public IPEndPoint EndPoint { get; }
        public PeerId? Id { get; set; }
        public PeerId? Via { get; set; }
        public long LastDial;
        public long NextDial;
        public int Failures;
        public long Seen;
        /// <summary>Higher is tried first: addresses that worked before beat addresses from a search.</summary>
        public int Rank;
        /// <summary>The member that introduced this peer said its router is strict, so dialing it also guesses ports (<see cref="GuessPorts"/>).</summary>
        public bool StrictRouter;
    }

    public ChatNode(ChatNodeOptions? options = null)
    {
        _options = options ?? new ChatNodeOptions();
        _relayForOthers = _options.RelayForOthers;
        _relayForFriends = _options.RelayForFriends;
        _typingIndicators = _options.TypingIndicators;
        _peerCache = new PeerCache(_options.PeerCachePath);
        _wakeBook = new WakeBook(_options.WakePeersPath);
        _clocks = new ClockOffsets(_options.ClockOffsetsPath);
        _blobs = new BlobStore(_options.AttachmentDirectory, _options.HistoryCipher);
        InitFileSwarm();
        _floodBans = new FloodBans(_options.Limits);
        _directHistory = new DirectHistory(_options.HistoryStore as IDirectHistoryStore, _options.MaxHistoryMessages, _options.MaxHistoryAge) { DeletedUpTo = DirectDeletedUpTo };
        LoadDeliveries();
        LoadPendingDirect();
        _turnOptions = _options.Traversal.Turn;
        _displayName = _options.DisplayName;
        _ownsIdentity = _options.Identity == null;
        _identity = _options.Identity ?? PeerIdentity.Generate();
        LoadAccountState();
        LoadOwnDevices();
        LoadRevocations();
        LoadAvatars();
        LoadProfiles();
        foreach (var blocked in _options.BlockedPeers) _blocked[blocked] = 0;
        // Blocks that came with the settings, in case the app's own list does not have them yet.
        lock (_acctGate)
            foreach (var e in _acct.Values.Where(e => e.Key.StartsWith(BlockPrefix, StringComparison.Ordinal) && !e.Deleted))
                if (IsValidPeerId(e.Key[BlockPrefix.Length..])) _blocked[new PeerId(e.Key[BlockPrefix.Length..])] = 0;
        _mux = new UdpMux(_options.ListenPort) { Log = _options.Log };
        _discoveries = _options.DiscoveryFactory?.Invoke(_mux) is { } custom ? new() { custom } : CreateDefaultDiscoveries();

        Network = new PeerNetwork(_identity, _mux, _options.Network);
        Network.ConnectionEstablished += OnConnectionEstablished;
        Network.ConnectionClosed += OnConnectionClosed;
        Network.ConnectFailed += OnConnectFailed;
        Network.RefusedClassical += OnRefusedClassical;
        Network.ConnectionPromoted += OnConnectionPromoted;
        Network.StandbyReady += OnStandbyReady;
        Network.RegisterChannel(ChannelIds.Chat, OnChatData);
        Network.RegisterChannel(ChannelIds.File, OnFileData);
        Network.RegisterChannel(ChannelIds.FileSwarm, OnFileSwarmData);
        Network.RegisterChannel(ChannelIds.Voice, OnVoiceData);
        Network.RegisterChannel(ChannelIds.Media, OnMediaData);
        Network.RegisterChannel(ChannelIds.Speed, OnSpeedData);

        if (_options.EnableRelaying)
        {
            Network.RelayForwardPolicy = (a, b) => MaySharedRoomRelay(a, b) || MayFriendRelay(a, b);
            Network.RelayStreamAllowance = TakeRelayedStreamAllowance;
            Network.IsMetered = IsOnSharedServer;
            Network.RelayedAcceptPolicy = MayAcceptRelayed;
            Network.KeepDirectStandby = KeepsDirectStandby;
        }
    }

    internal UdpMux Mux => _mux;

    private List<IPeerDiscovery> CreateDefaultDiscoveries()
    {
        var members = new List<IPeerDiscovery> { new DhtDiscovery(_mux, _options.Dht, _identity) };
        if (_options.EnableLocalDiscovery)
        {
            try { members.Add(new LocalServiceDiscovery(_mux.LocalPort, _options.Log)); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                _options.Log?.Invoke($"local network discovery unavailable: {ex.Message}");
            }
        }
        return members;
    }

    public PeerId Id => _identity.Id;
    public string DisplayName => _displayName;
    public int LocalPort => _mux.LocalPort;

    public PeerNetwork Network { get; }

    public IPeerDiscovery Discovery => _discoveries.Count == 1 ? _discoveries[0] : new CompositeDiscovery(_discoveries, _options.Log);
    public IReadOnlyCollection<PeerInfo> ConnectedPeers => _peers.Values.Select(p => p.Info).ToList();
    public IReadOnlyCollection<ChatRoom> Rooms => _rooms.Values.ToList();

    public NetworkStatus NetworkStatus { get; private set; } = NetworkStatus.Unknown;

    public event Action<NetworkStatus>? NetworkStatusChanged;

    public VpnState VpnState => _tunnel?.State ?? VpnState.Disconnected;

    public event Action<VpnState>? VpnStateChanged;

    /// <summary>Someone we are connected to changed their display name.</summary>
    public event Action<PeerInfo>? PeerRenamed;

    public event Action<PeerInfo>? PeerConnected;
    public event Action<PeerInfo>? PeerDisconnected;

    public event Action<DirectChat>? IncomingDirectChat;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _mux.Start();
        _ = Task.Run(() => _blobs.SealExisting());
        StartSpeedProbes();
        StartFileSwarm();
        // Anyone looking for this person by their account id has to find every one of their devices.
        var peerTopics = AccountId == Id ? new[] { Topics.ForPeer(Id) } : new[] { Topics.ForPeer(Id), Topics.ForPeer(AccountId) };
        foreach (var d in _discoveries)
            foreach (var peerTopic in peerTopics)
                _ = RunLoopAsync(() => d.AnnounceAsync(peerTopic, _cts.Token), $"peer announce ({d.GetType().Name})");
        _ = RunLoopAsync(() => { PurgeExpiredDirect(null); return Task.CompletedTask; }, "disappearing messages", null, SweepGap);
        _ = Task.Run(OutboxLoopAsync);
        _ = Task.Run(RedialLoopAsync);
        _ = Task.Run(FriendRelayLoopAsync);
        if (_options.FindOwnDevices) _ = Task.Run(SiblingLoopAsync);
        if (_discoveries.OfType<IPeerRecords>().Any())
            _ = RunLoopAsync(PublishRecordAsync, "address record", null, TimeSpan.FromMinutes(3));
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnAddressChanged;
        if (_options.Vpn != null || TraversalEnabled)
            _ = Task.Run(() => StartNetworkAsync(_cts.Token));
    }

    private bool TraversalEnabled => _options.Traversal.Enabled && (_options.DiscoveryFactory == null || _options.TraversalForTests);

    private async Task StartNetworkAsync(CancellationToken ct)
    {
        if (_options.Vpn != null)
        {
            try { await ConnectVpnCoreAsync(_options.Vpn, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or InvalidOperationException)
            {
                _options.Log?.Invoke($"VPN could not start: {ex.Message}");
            }
        }
        await RefreshNetworkAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> ConnectVpnAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        Start();
        bool connected = await ConnectVpnCoreAsync(config, ct).ConfigureAwait(false);
        await RefreshNetworkAsync(ct).ConfigureAwait(false);
        return connected;
    }

    public async Task DisconnectVpnAsync(CancellationToken ct = default)
    {
        DetachTunnel();
        await RefreshNetworkAsync(ct).ConfigureAwait(false);
    }

    private void DetachTunnel()
    {
        var tunnel = Interlocked.Exchange(ref _tunnel, null);
        if (tunnel == null) return;
        StopForwarding();
        _mux.Tunnel = null;
        tunnel.Dispose();
        VpnStateChanged?.Invoke(VpnState.Disconnected);
    }

    private async Task<bool> ConnectVpnCoreAsync(WireGuardConfig config, CancellationToken ct)
    {
        DetachTunnel();
        DetachGateway();      // a VPN carries the traffic itself: it has the say
        var tunnel = new WireGuardTunnel(config, _mux, _options.Log);
        tunnel.StateChanged += state => { if (ReferenceEquals(_tunnel, tunnel)) VpnStateChanged?.Invoke(state); };
        _tunnel = tunnel;
        _mux.Tunnel = tunnel;
        try
        {
            bool connected = await tunnel.ConnectAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            _options.Log?.Invoke(connected ? $"VPN connected to {config.Endpoint}" : $"VPN handshake with {config.Endpoint} timed out; still trying");
            return connected;
        }
        catch
        {
            DetachTunnel();
            throw;
        }
    }

    /// <summary>
    /// Not one STUN server answered and nothing set up by Yaparr (a VPN, the gateway) is carrying the traffic: the device is offline, or its network blocks UDP. An app that is signed in to a
    /// Yaparr Cloud server can then connect the gateway (<see cref="ConnectGatewayAsync"/>). Raised from a background thread, after each check of the network.
    /// </summary>
    public event Action? UdpBlocked;

    /// <summary>Whether the Yaparr Cloud gateway is carrying this device's UDP traffic (see <see cref="GatewayTunnel"/>).</summary>
    public VpnState GatewayState => _gateway?.State ?? VpnState.Disconnected;

    public event Action<VpnState>? GatewayStateChanged;

    /// <summary>The service held something back (speed, the day's limit, destination or size: see <see cref="GatewayFrames"/>).</summary>
    public event Action<byte>? GatewayLimited;

    /// <summary>
    /// Sends this device's UDP traffic through a Yaparr Cloud gateway (for a network that blocks UDP), then looks at the network again through it. False if it did not connect, or a VPN is
    /// already carrying the traffic (that has the say). <paramref name="link"/> makes one connection each time it has to (see <see cref="WebSocketGatewayLink"/>).
    /// </summary>
    public async Task<bool> ConnectGatewayAsync(Func<IGatewayLink> link, string what = "Yaparr Cloud", CancellationToken ct = default)
    {
        Start();
        if (_tunnel != null) return false;
        DetachGateway();
        var gateway = new GatewayTunnel(link, _mux, _options.Log, what);
        gateway.StateChanged += state => { if (ReferenceEquals(_gateway, gateway)) GatewayStateChanged?.Invoke(state); };
        gateway.Limited += reason => { if (ReferenceEquals(_gateway, gateway)) GatewayLimited?.Invoke(reason); };
        _gateway = gateway;
        _mux.Tunnel = gateway;
        _gatewayWatch = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _ = Task.Run(() => WatchGatewayAsync(gateway, _gatewayWatch.Token));
        bool connected;
        try { connected = await gateway.ConnectAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
        catch
        {
            DetachGateway();
            throw;
        }
        if (!connected) { DetachGateway(); return false; }
        await RefreshNetworkAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task DisconnectGatewayAsync(CancellationToken ct = default)
    {
        DetachGateway();
        await RefreshNetworkAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// While the gateway carries the traffic: from time to time, ask the STUN servers from the socket itself, past the gateway. Two answers in a row mean UDP is not blocked any more, and the
    /// gateway is let go (and the network looked at again without it), so the traffic is direct again as soon as it can be.
    /// </summary>
    private async Task WatchGatewayAsync(GatewayTunnel gateway, CancellationToken ct)
    {
        int working = 0;
        try
        {
            while (!ct.IsCancellationRequested && ReferenceEquals(_gateway, gateway))
            {
                await Task.Delay(_options.GatewayProbeInterval, ct).ConfigureAwait(false);
                if (!ReferenceEquals(_gateway, gateway) || gateway.State != VpnState.Connected) { working = 0; continue; }
                bool direct;
                try { direct = await NatProbe.DirectUdpWorksAsync(_mux, _options.Traversal.StunServers, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is SocketException or InvalidOperationException) { direct = false; }
                working = direct ? working + 1 : 0;
                if (working < 2) continue;
                _options.Log?.Invoke("UDP gets out of this network again; letting the Yaparr Cloud gateway go");
                if (!ReferenceEquals(_gateway, gateway)) return;
                DetachGateway();                                    // this ends the watch (and its token), so the look at the network below has the node's own
                await RefreshNetworkAsync(_cts.Token).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) { }
    }

    private void DetachGateway()
    {
        var gateway = Interlocked.Exchange(ref _gateway, null);
        if (gateway == null) return;
        var watch = Interlocked.Exchange(ref _gatewayWatch, null);
        try { watch?.Cancel(); } catch (ObjectDisposedException) { }
        if (ReferenceEquals(_mux.Tunnel, gateway)) _mux.Tunnel = null;
        gateway.Dispose();
        GatewayStateChanged?.Invoke(VpnState.Disconnected);
    }

    public TurnOptions? Turn => _turnOptions;

    /// <summary>The TURN server the user set up, when it is switched on.</summary>
    internal TurnOptions? EffectiveTurn() => _turnOptions is { Enabled: true, Server.Length: > 0 } ? _turnOptions : null;

    public async Task ConfigureTurnAsync(TurnOptions? turn, CancellationToken ct = default)
    {
        _turnOptions = turn;
        Start();
        await RefreshNetworkAsync(ct).ConfigureAwait(false);
    }

    private async Task RefreshNetworkAsync(CancellationToken ct)
    {
        if (!TraversalEnabled) return;
        await _networkGate.WaitAsync(ct).ConfigureAwait(false);
        try { await SetupTraversalAsync(ct).ConfigureAwait(false); }
        finally { _networkGate.Release(); }
    }

    private async Task SetupTraversalAsync(CancellationToken ct)
    {
        try
        {
            var traversal = _options.Traversal;
            var turnOptions = EffectiveTurn();
            PortMapping? mapping = null;
            _turn?.Dispose();
            _turn = null;
            _mux.AdvertisedPort = null;   // whatever opened it last time is asked again
            string? vpn = _tunnel is { State: VpnState.Connected } ? $"VPN {_tunnel.Describe()}"
                : _gateway is { State: VpnState.Connected } ? _gateway.Describe() : null;
            _networkSetupError = null;
            if (traversal.PortMapping && _tunnel == null && _gateway == null)
            {
                // The router not being asked (or not answering) must not stop finding out what the network is like.
                try
                {
                    _mapper = new PortMapper(_mux.LocalPort, log: _options.Log);
                    mapping = await _mapper.MapAsync(ct).ConfigureAwait(false);
                    if (mapping != null) _mux.AdvertisedPort = mapping.ExternalEndPoint.Port;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Log?.Invoke($"port mapping failed: {ex.Message}");
                }
            }

            // With a VPN carrying the traffic it is the VPN that can open a port, if the provider forwards them.
            // Asked alongside the look at the network, so that a VPN which never answers does not hold that up.
            var tunnel = _tunnel;
            var throughVpn = traversal.PortMapping && tunnel != null ? MapThroughVpnAsync(tunnel, ct) : null;

            var nat = await NatProbe.RunAsync(_mux, traversal.StunServers, ct).ConfigureAwait(false);
            if (throughVpn != null) mapping = await throughVpn.ConfigureAwait(false);
            if (mapping?.Method == "VPN") mapping = SeenAt(mapping, nat.PublicEndPoint);
            PublishNetwork(new NetworkStatus(nat, mapping, null, vpn));
            // Not one STUN server answered, with nothing in the way of UDP set up by Yaparr: the network is offline or blocks UDP. Told, so an app that can reach a Yaparr Cloud
            // server over the web can offer the gateway.
            if (nat.Type == NatType.Unknown && nat.PublicEndPoint == null && mapping == null && _tunnel == null && _gateway == null) UdpBlocked?.Invoke();

            bool needRelay = mapping == null && nat.Type is NatType.Symmetric or NatType.Unknown;
            if (turnOptions is { Enabled: true } turn && (needRelay || turn.Always))
            {
                _turn = new TurnClient(_mux, turn, _options.Log);
                if (await _turn.AllocateAsync(ct).ConfigureAwait(false))
                    PublishNetwork(new NetworkStatus(nat, mapping, _turn.RelayedEndPoint, vpn));
            }
            else if (needRelay)
            {
                _options.Log?.Invoke("TURN relay is off; connections from some networks may fail");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _networkSetupError = ex.Message;
            _options.Log?.Invoke($"network setup failed: {ex.Message}");
        }
    }

    private async Task<PortMapping?> MapThroughVpnAsync(WireGuardTunnel tunnel, CancellationToken ct)
    {
        if (_forwarding == null)
        {
            if (TunnelPortMapper.GatewayFor(tunnel.Config) is not { } gateway) return null;
            var forwarding = new TunnelPortMapper(tunnel, gateway, _mux.LocalPort, _options.Log);
            forwarding.Changed += mapped =>
            {
                if (!ReferenceEquals(_forwarding, forwarding)) return;
                var seen = mapped == null ? null : SeenAt(mapped, NetworkStatus.Nat.PublicEndPoint);
                Advertise(seen);
                PublishNetwork(NetworkStatus with { Mapping = seen });
            };
            _forwarding = forwarding;
        }
        var mapping = await _forwarding.MapAsync(ct).ConfigureAwait(false);
        Advertise(mapping);
        return mapping;
    }

    // The port peers are told to use. While one is forwarded they all arrive from the gateway's one local address, as behind a reverse proxy.
    private void Advertise(PortMapping? mapping)
    {
        _mux.AdvertisedPort = mapping?.ExternalEndPoint.Port;
        Network.SharesProxyAddress = PublicEndPoint != null || mapping != null;
    }

    // The gateway may not have said what address the port is at: it is the one the VPN is seen at.
    private static PortMapping? SeenAt(PortMapping mapping, IPEndPoint? seen) =>
        !mapping.ExternalEndPoint.Address.Equals(IPAddress.Any) ? mapping
        : seen == null ? null
        : mapping with { ExternalEndPoint = new IPEndPoint(seen.Address, mapping.ExternalEndPoint.Port) };

    private void StopForwarding()
    {
        var forwarding = Interlocked.Exchange(ref _forwarding, null);
        if (forwarding == null) return;
        forwarding.Dispose();
        _mux.AdvertisedPort = null;
        Network.SharesProxyAddress = PublicEndPoint != null;
    }

    private void PublishNetwork(NetworkStatus status)
    {
        NetworkStatus = status;
        foreach (var own in new[] { status.Nat.PublicEndPoint, status.Mapping?.ExternalEndPoint, status.Relay })
            if (own != null) _peerCache.RememberSelf(own);
        _options.Log?.Invoke($"network: {status.Describe()}");
        NetworkStatusChanged?.Invoke(status);
        AnnounceRelayCapability();
        if (_started) _ = PublishRecordAsync();
    }

    public void Dispose()
    {
        _cts.Cancel();
        DisposeFileSwarm();
        SaveDeliveries();
        if (_options.OwnsHistoryStore && _options.HistoryStore is IDisposable store) store.Dispose();
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        _peerCache.Save();
        _wakeBook.Save();
        // Who has been in each room is written when it changes and every so often; this catches the last few.
        foreach (var room in _rooms.Values.ToList()) MaintainRoster(room);
        foreach (var room in _rooms.Values.ToList()) LeaveRoomCore(room);
        Network.Dispose();
        _turn?.Dispose();
        _forwarding?.Dispose();   // gives the port back while the tunnel is still there
        _mux.Tunnel = null;
        _tunnel?.Dispose();
        _gateway?.Dispose();
        if (_mapper != null)
        {
            try { _mapper.UnmapAsync().Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
            _mapper.Dispose();
        }
        foreach (var d in _discoveries) d.Dispose();
        _mux.Dispose();
        if (_ownsIdentity) _identity.Dispose();
    }

    /// <summary>
    /// Joins a room. A room is its key: the DHT topic is derived from it, so only people who hold it can find the room
    /// or its members, and each connection proves it knows the key. The label is only for display and is not shared.
    /// </summary>
    public Task<ChatRoom> JoinRoomAsync(RoomKey key, string label = "room", CancellationToken ct = default) =>
        JoinCoreAsync(new ChatRoom(this, label, key), ct);

    private async Task<ChatRoom> JoinCoreAsync(ChatRoom room, CancellationToken ct)
    {
        Start();
        room.History = _histories.GetOrAdd(room.Key, k =>
            new RoomHistory(k, _options.HistoryStore, _options.MaxHistoryMessages, _options.MaxHistoryAge));
        if (!_rooms.TryAdd(room.Key, room))
        {
            var existing = _rooms[room.Key];
            if (room.CurrentKey.Epoch > existing.Epoch) AdoptKey(existing, room.CurrentKey);
            return existing;
        }
        LoadSounds(room);
        LoadGifs(room);
        LoadPins(room);
        LoadPlaylist(room);
        LoadPqKeys(room);
        LoadRoles(room);
        LoadMods(room);
        LoadChannels(room);
        LoadRoster(room);
        LoadRekeyState(room);
        NoteRoomChanged(room, joined: true);
        AskSiblingsForRoster(room);

        foreach (var peer in _peers.Values)
        {
            Send(peer.Connection, new Wire { Type = Wire.Join, Room = RefTo(room, peer) });
            if (peer.Declares(RefFrom(room, peer))) OnPeerEntersRoom(peer, room);
        }

        // The cache lists the most recently seen first.
        int rank = _peerCache.For(room.Key).Count;
        foreach (var (cachedId, cachedEndPoint) in _peerCache.For(room.Key))
            if (cachedId != Id) AddCandidate(cachedEndPoint, cachedId, null).Rank = Math.Max(1, rank--);

        _ = RunRoomDiscoveryAsync(room);
        _ = RunLoopAsync(() => MaintainRoomAsync(room), $"maintain {room.Name}", () => !_rooms.ContainsKey(room.Key), _options.MaintenanceInterval);
        // Streams are watched on their own, more often: a viewer below a parent that vanished should not wait for the next general round.
        _ = RunLoopAsync(() => { MaintainMedia(room, Environment.TickCount64); return Task.CompletedTask; }, $"streams {room.Name}", () => !_rooms.ContainsKey(room.Key),
            TimeSpan.FromMilliseconds(Math.Clamp(_options.MediaEdgeTimeout.TotalMilliseconds / 4, 100, 2000)));
        return room;
    }

    private string RefTo(ChatRoom room, PeerState peer) => room.RefFor(peer.Connection.SessionId!, Id);
    private static string RefFrom(ChatRoom room, PeerState peer) => room.RefFor(peer.Connection.SessionId!, peer.Id);

    private ChatRoom? ResolveRoom(PeerState peer, string reference)
    {
        var sessions = peer.Sessions();
        return _rooms.Values.FirstOrDefault(r => sessions.Any(s => SameProof(r.RefFor(s, peer.Id), reference)));
    }

    // The reference is a keyed hash that proves the sender knows the room secret, so it is compared in constant time: how soon a
    // comparison fails must not tell the sender how much of a guess was right.
    private static bool SameProof(string expected, string given) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(given));

    internal Task LeaveRoomAsync(ChatRoom room)
    {
        // Out of the outbox first, so that a confirmation on its way does not write the room's details back.
        foreach (var (id, outgoing) in _outbox.ToList())
            if (outgoing.Room == room) _outbox.TryRemove(id, out _);
        ForgetDeliveries(RoomScope(room));
        LeaveRoomCore(room);
        NoteRoomChanged(room, joined: false);
        return Task.CompletedTask;
    }

    private void LeaveRoomCore(ChatRoom room)
    {
        if (!_rooms.TryRemove(room.Key, out _)) return;
        room.ActiveVoice?.Dispose();
        foreach (var g in room.Media.Values.ToList())
        {
            if (g.IsRoot) StopMedia(g);
            else LeaveMedia(g);
        }
        var gone = SignedPresence.Create(_identity, room.Key, DisplayName, NextTimestamp(), gone: true);
        foreach (var peer in _peers.Values)
        {
            if (room.MemberStates.ContainsKey(peer.Id))
                Send(peer.Connection, new Wire { Type = Wire.Presence, Room = RefTo(room, peer), Pres = new[] { gone } });
            Send(peer.Connection, new Wire { Type = Wire.Leave, Room = RefTo(room, peer) });
        }
    }

    // Looks for the room's members now and then. While nobody has been found, it searches again after a few seconds
    // instead of waiting a whole interval: on a new machine the first search is slow, and whoever announced while it ran
    // is not in its answer.
    private async Task RunRoomDiscoveryAsync(ChatRoom room)
    {
        int quick = 0;
        long lastAnnounce = 0;
        try
        {
            while (!_cts.IsCancellationRequested && _rooms.ContainsKey(room.Key))
            {
                bool alone = room.MemberStates.IsEmpty && room.Indirect.IsEmpty;
                long now = Environment.TickCount64;
                bool announce = ShouldAnnounce(alone, quick, lastAnnounce == 0 ? long.MaxValue : now - lastAnnounce, _options.AloneAnnounceInterval);
                if (announce) lastAnnounce = now;
                try { await DiscoverRoomAsync(room, announce, _cts.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Log?.Invoke($"room {room.Name} failed: {ex.Message}");
                }
                alone = room.MemberStates.IsEmpty && room.Indirect.IsEmpty;
                var delay = NextDiscoveryDelay(_options.DiscoveryInterval, alone, quick);
                quick = alone ? quick + 1 : 0;
                await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Whether this search also announces us. Always while someone is around and on the first search, and while alone again every
    /// <paramref name="aloneInterval"/>: what is announced is forgotten by the network after a while, and a first announcement made
    /// while the network was still warming up may have reached the wrong nodes, so someone alone would not be found until a restart.
    /// </summary>
    internal static bool ShouldAnnounce(bool alone, int quickSoFar, long msSinceLastAnnounce, TimeSpan aloneInterval) =>
        !alone || quickSoFar == 0 || msSinceLastAnnounce >= aloneInterval.TotalMilliseconds;

    private const int QuickSearches = 8;
    private static readonly TimeSpan QuickSearchGap = TimeSpan.FromSeconds(4);

    /// <summary>The wait before the next search: short for the first few while alone, the usual interval otherwise.</summary>
    internal static TimeSpan NextDiscoveryDelay(TimeSpan interval, bool alone, int quickSoFar) =>
        alone && quickSoFar < QuickSearches && interval > QuickSearchGap ? QuickSearchGap : interval;

    private async Task DiscoverRoomAsync(ChatRoom room, bool announce, CancellationToken ct)
    {
        await Task.WhenAll(_discoveries.Select(async d =>
        {
            try
            {
                // After the secret was replaced the old places are kept up for a while, so that listed people who were away can still find us.
                foreach (var topic in TopicsOf(room))
                {
                    if (announce) await d.AnnounceAsync(topic, ct).ConfigureAwait(false);
                    var found = await d.FindPeersAsync(topic, ct).ConfigureAwait(false);
                    if (found.Any(IsSomeoneElse) && d is not LocalServiceDiscovery) _lastFoundAt = Environment.TickCount64;
                    _options.Log?.Invoke($"room '{room.Name}' via {d.GetType().Name}: {found.Count} endpoint(s){(found.Count > 0 ? ": " + string.Join(", ", found) : "")}");
                    if (_options.TargetConnections <= 0)
                    {
                        foreach (var ep in found) Network.Connect(ep);
                        continue;
                    }
                    foreach (var ep in found) AddCandidate(ep, null, null);
                }
                if (_options.TargetConnections > 0) TopUpConnections(room);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _options.Log?.Invoke($"{d.GetType().Name} failed for room '{room.Name}': {ex.Message}");
            }
        })).ConfigureAwait(false);
    }

    /// <summary>Off only in tests, to stand in for a version that does not sign its messages.</summary>
    internal bool SignMessages { get; set; } = true;

    internal string SendRoomMessage(ChatRoom room, string text, string? channel)
    {
        channel = RoomChannels.Normalize(channel);
        if (channel != RoomChannels.DefaultText && channel != RoomChannels.StartMarker && FindChannel(room, channel) is not { Kind: ChannelKind.Text })
            throw new InvalidOperationException("There is no such text channel in this room.");
        var message = SignedMessage.Create(_identity, room.Key, DisplayName, text, NextTimestamp(), channel);
        NoteOwnFileOffer(text, message.Ts, SignedMessage.Key(message));
        if (SignMessages) message = message with { Pq = SignPq(SignedMessage.PqPayload(room.Key, message)) };
        room.History.TryAdd(message);
        QueueForMailbox(room, message);
        _options.Log?.Invoke($"sending a message in '{room.Name}' to {room.MemberStates.Count} member(s)");
        var members = room.MemberStates.Values.ToList();
        var outgoing = new Outgoing(message.Id) { Room = room, Signed = message, SentAt = Environment.TickCount64, Disappears = MessageEnvelope.Parse(text).DisappearAfter != null };
        // Your own other devices get it too, but they are not who it is delivered to: a room where only your phone is on has nobody to deliver to yet.
        foreach (var member in members) if (!IsOwnDevice(member)) outgoing.Targets.Add(member.Id);
        _outbox[message.Id] = outgoing;
        foreach (var member in members)
            Send(member.Connection, new Wire { Type = Wire.Message, Room = RefTo(room, member), Msgs = new[] { message } });
        PublishDelivery(outgoing);
        WakeAbsentInRoom(room, MentionedAccounts(room, text));
        return message.Id;
    }

    private sealed class Outgoing
    {
        public Outgoing(string id) => Id = id;
        public string Id { get; }
        public ChatRoom? Room { get; init; }
        public StoredMessage? Signed { get; init; }
        public PeerId? DirectPeer { get; init; }
        public Wire? DirectWire { get; init; }
        /// <summary>A message on a timer: nothing is written down about who it went to.</summary>
        public bool Disappears;
        /// <summary>No longer tracked: what is known of it now is what stays.</summary>
        public bool Done;
        public long SentAt;
        /// <summary>A direct message written while nobody of theirs was connected: it goes to whichever device connects, for as long as messages are kept.</summary>
        public bool Queued;
        public readonly HashSet<PeerId> Targets = new();
        public readonly HashSet<PeerId> Acked = new();
        public DeliveryStatus? Last;
        public readonly Queue<DeliveryStatus> Unraised = new();
        public bool Raising;
    }

    /// <summary>Who a message was sent to and who has confirmed it: live while it is tracked (about ten minutes after sending), then as last known (see <see cref="ChatNodeOptions.DeliveryPath"/>).</summary>
    public IReadOnlyList<DeliveryRecipient> GetDeliveryDetails(string messageId)
    {
        return _outbox.TryGetValue(messageId, out var o) ? DeliveryRecipients(o) : KeptDeliveryDetails(messageId);
    }

    private IReadOnlyList<DeliveryRecipient> DeliveryRecipients(Outgoing o)
    {
        PeerId[] targets, acked;
        lock (o) { targets = o.Targets.ToArray(); acked = o.Acked.ToArray(); }
        return targets.GroupBy(AccountOf)
            .Select(g => new DeliveryRecipient(g.Key, GetPeerInfo(g.First())?.DisplayName ?? DirectNameOf(g.Key) ?? g.Key.Short, g.Any(acked.Contains)))
            .OrderBy(r => r.Delivered).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private void PublishDelivery(Outgoing o)
    {
        DeliveryStatus status;
        bool raise;
        lock (o)
        {
            int total = o.Targets.Count;
            int delivered = o.Targets.Count(o.Acked.Contains);
            var state = total == 0 ? DeliveryState.Queued
                : delivered == total ? DeliveryState.Delivered
                : !o.Done && Environment.TickCount64 - o.SentAt < _options.AckTimeout.TotalMilliseconds ? DeliveryState.Sending
                : delivered == 0 ? DeliveryState.NotDelivered : DeliveryState.PartlyDelivered;
            if (o.Done && state == DeliveryState.Queued) state = DeliveryState.NotDelivered;
            status = new DeliveryStatus(o.Id, state, delivered, total, o.Done);
            if (status == o.Last) return;
            o.Last = status;
            o.Unraised.Enqueue(status);
            raise = !o.Raising;
            o.Raising = true;
        }
        KeepDelivery(o);     // not under the message's lock: it looks up names
        if (raise) RaiseDeliveries(o);
    }

    // One thread at a time tells what became of a message, in the order it was worked out. Acknowledgements arrive on several threads, and without this
    // an older figure could be told after a newer one and stay on show. The listeners are not called under the lock.
    private void RaiseDeliveries(Outgoing o)
    {
        bool done = false;
        try
        {
            while (true)
            {
                DeliveryStatus? status;
                lock (o)
                    if (!o.Unraised.TryDequeue(out status)) { o.Raising = false; done = true; return; }
                if (o.Room != null) o.Room.RaiseDelivery(status);
                else if (o.DirectPeer is { } peer && _directChats.TryGetValue(peer, out var chat)) chat.RaiseDelivery(status);
            }
        }
        finally { if (!done) lock (o) o.Raising = false; }   // a listener threw
    }

    private int _networkKickPending;

    private void OnAddressChanged(object? sender, EventArgs e) => NotifyNetworkChanged();

    /// <summary>The machine's network changed (reported by the system or by <see cref="NotifyNetworkChanged"/>); connections on the old network are likely to drop.</summary>
    public event Action? NetworkChanged;

    /// <summary>
    /// Call when the machine's network changed (Wi-Fi to cable, resume from sleep, VPN toggled outside the app).
    /// The NAT type and port mapping are checked again and dropped peers are redialed soon after.
    /// Several calls close together become one check.
    /// </summary>
    public void NotifyNetworkChanged()
    {
        NetworkChanged?.Invoke();
        if (_cts.IsCancellationRequested || Interlocked.Exchange(ref _networkKickPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000, _cts.Token).ConfigureAwait(false);
                Volatile.Write(ref _networkKickPending, 0);
                _options.Log?.Invoke("network changed; checking the connection again");
                // Sessions on the old network are going to fail; make sure they are dialed again as soon as they drop.
                _backoff.Clear();
                // The new network may not block UDP: the gateway is let go, and if it does, the check says so (UdpBlocked) and the app offers it again.
                if (_gateway != null) DetachGateway();
                _ = ProbeConnectionsAsync(_cts.Token);
                await RefreshNetworkAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            finally { Volatile.Write(ref _networkKickPending, 0); }
        });
    }

    /// <summary>
    /// After the network changed, finds the connections that no longer get through and closes them, so they are dialed again on the new network in
    /// seconds instead of when they go silent (<see cref="PeerNetworkOptions.IdleTimeout"/>, 35 seconds). A connection is known by the address it
    /// talks to, so once this device's address changes the other end no longer knows the packets, and it has to be made again. Each one is asked to
    /// answer (<see cref="PeerConnection.Probe"/>); one that says it answers gets five seconds, an older version (which only pings every ten seconds)
    /// thirteen. One that answered stays as it was.
    /// </summary>
    private async Task ProbeConnectionsAsync(CancellationToken ct)
    {
        try
        {
            long since = Environment.TickCount64;
            var asked = Network.Connections.Where(c => c.State == ConnectionState.Established).ToList();
            if (asked.Count == 0) return;
            foreach (var conn in asked) conn.Probe();
            await Task.Delay(5000, ct).ConfigureAwait(false);
            CloseSilent(asked.Where(c => c.AnswersProbes), since);
            await Task.Delay(8000, ct).ConfigureAwait(false);
            CloseSilent(asked.Where(c => !c.AnswersProbes), since);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _options.Log?.Invoke("checking connections after a network change failed: " + ex.Message); }
    }

    private void CloseSilent(IEnumerable<PeerConnection> connections, long since)
    {
        foreach (var conn in connections)
        {
            if (conn.State != ConnectionState.Established || conn.LastReceivedAt >= since) continue;
            _options.Log?.Invoke($"{(conn.RemoteId is { } id ? id.Value[..8] : "a peer")}: no answer since the network changed; connecting again");
            conn.Close();
        }
    }

    private sealed class EventWindow { public long Start; public int Count, Skipped; }
    private readonly ConcurrentDictionary<PeerId, EventWindow> _eventWindows = new();

    // Connection events for one peer are logged freely at first, then only a few per ten seconds. A connection
    // that keeps flapping used to write over a thousand lines a minute and bury everything else in the log.
    private void LogPeerEvent(PeerId peer, string message)
    {
        var w = _eventWindows.GetOrAdd(peer, _ => new EventWindow());
        string? summary = null;
        bool write;
        lock (w)
        {
            long now = Environment.TickCount64;
            if (now - w.Start >= 10_000)
            {
                if (w.Skipped > 0) summary = $"{peer.Short}: {w.Skipped} more connection event(s) in the last 10s were not logged";
                w.Start = now; w.Count = 0; w.Skipped = 0;
            }
            write = ++w.Count <= 8;
            if (!write) w.Skipped++;
        }
        if (summary != null) _options.Log?.Invoke(summary);
        if (write) _options.Log?.Invoke(message);
    }

    // Someone who closed on us while we have as many connections as we aim for most likely has too many, and would drop us again: dialled straight
    // back, that went round every few seconds in a call of more than the limit, with everything about the room resent each time. Wait as long as
    // they refuse to dial us. With fewer connections, or to a friend, hurry: they may only have restarted. But not a second time in a row.
    private long FirstRedialMs(PeerState peer, bool turnedAwayBefore) =>
        peer.Connection.ClosedByRemote && _options.TargetConnections > 0 && !IsFriend(peer) && (turnedAwayBefore || People(_peers.Values) >= _options.TargetConnections)
            ? BackoffMs + Random.Shared.Next(10_000)
            : 1000;

    private const int FastRedialAttempts = 12;
    private const int MaxRedialAttempts = 60;

    // A peer that was connected and dropped is tried again quickly (1s, 2s, 4s ... up to 30s)
    // instead of waiting for the next discovery round. A peer that stays away (asleep, offline) is then tried
    // every 5 minutes for several hours, because dropping it would leave us disconnected until a restart.
    private async Task RedialLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                long now = Environment.TickCount64;
                foreach (var (id, r) in _redial)
                {
                    if (_peers.ContainsKey(id) || r.Attempts >= MaxRedialAttempts || IsBackedOff(id.Value, now))
                    {
                        _redial.TryRemove(id, out _);
                        continue;
                    }
                    if (now < r.Next) continue;
                    // With as many connections as we aim for there is nobody to make up for. Dialled all the same, a full member let us in for a few
                    // seconds and then dropped us again, and each time everything about the room went over the connection once more.
                    if (r.Optional && People(_peers.Values) >= _options.TargetConnections) { r.Next = now + 5_000; continue; }
                    r.Attempts++;
                    r.Next = now + (r.Attempts > FastRedialAttempts ? 300_000 : Math.Min(30_000, 1000L << Math.Min(r.Attempts, 5)));
                    _options.Log?.Invoke($"reconnecting to {id.Short} at {r.EndPoint} (attempt {r.Attempts})");
                    Network.Connect(r.EndPoint, id);
                    // If the old address keeps failing the peer may have moved; its address record knows where it is now.
                    if (r.Attempts is 3 or 7 || r.Attempts > FastRedialAttempts) _ = RefreshRedialAsync(id, r);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Our own internet-reachable IPv6 addresses on this port. IPv6 needs no address translation, so these are the
    /// addresses other people can use directly, provided a firewall lets the port through.
    /// </summary>
    private IEnumerable<IPEndPoint> LocalIPv6EndPoints()
    {
        if (!_mux.DualStack) yield break;
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (Yaparr.Discovery.Dht.PeerRecord.IsReachableIPv6(unicast.Address))
                    yield return new IPEndPoint(unicast.Address, _mux.LocalPort);
            }
        }
    }

    private readonly SemaphoreSlim _recordGate = new(1, 1);
    private string _recordPublished = "";
    private long _recordPublishedAt;
    private const long RecordRefreshMs = 40 * 60_000;

    /// <summary>
    /// Publishes where we can be reached (our public address, port mapping and relay) as a signed record in the DHT.
    /// Done when the addresses change and otherwise every 40 minutes, before the DHT forgets the old copy.
    /// </summary>
    private async Task PublishRecordAsync()
    {
        if (_cts.IsCancellationRequested || !await _recordGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var status = NetworkStatus;
            var endpoints = new[] { PublicEndPoint, status.Mapping?.ExternalEndPoint, status.Nat.PublicEndPoint, status.Relay }
                .OfType<IPEndPoint>().Concat(_options.AdvertisedEndPoints).Concat(LocalIPv6EndPoints()).Distinct().ToList();
            var relays = ListedFriendRelays();
            // Nothing to say and nothing said before. (Having listed a friend, we publish the empty record too, so that the listing does not stay up.)
            if (endpoints.Count == 0 && relays.Count == 0 && _recordPublished.Length == 0) return;

            string fingerprint = string.Join(",", endpoints) + string.Concat(relays.Select(r => $" via {r.Relay.Short} {r.EndPoint}"));
            long now = Environment.TickCount64;
            if (fingerprint == _recordPublished && now - _recordPublishedAt < RecordRefreshMs) return;

            int stored = 0;
            foreach (var records in _discoveries.OfType<IPeerRecords>())
                stored += await records.PublishAsync(endpoints, relays, _cts.Token).ConfigureAwait(false);
            _options.Log?.Invoke($"published our address ({fingerprint}) to the DHT; {stored} node(s) stored it");
            if (stored > 0) { _recordPublished = fingerprint; _recordPublishedAt = now; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Log?.Invoke($"could not publish our address record: {ex.Message}");
        }
        finally { _recordGate.Release(); }
    }

    private readonly ConcurrentDictionary<PeerId, (long At, Task<IReadOnlyList<IPEndPoint>> Result)> _recordLookups = new();

    // One lookup per peer at a time, and its answer is reused for a minute (a lookup can take many seconds).
    private Task<IReadOnlyList<IPEndPoint>> LookupRecordCachedAsync(PeerId peer, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (_recordLookups.TryGetValue(peer, out var cached) && (!cached.Result.IsCompleted || now - cached.At < 60_000))
            return cached.Result;
        var task = LookupRecordAsync(peer, _cts.Token);
        _recordLookups[peer] = (now, task);
        return task;
    }

    private async Task<IReadOnlyList<IPEndPoint>> LookupRecordAsync(PeerId peer, CancellationToken ct)
    {
        var all = new List<IPEndPoint>();
        foreach (var records in _discoveries.OfType<IPeerRecords>())
        {
            try
            {
                // The device whose id this is, and, if it is a person's account id, their other devices too.
                var own = records.LookupAsync(peer, ct);
                var others = records.LookupAccountAsync(peer, ct);
                all.AddRange(await own.ConfigureAwait(false));
                all.AddRange(await others.ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _options.Log?.Invoke($"address lookup for {peer.Short} failed: {ex.Message}");
            }
        }
        var usable = all.Distinct().Where(IsSomeoneElse).ToList();
        NoteListed(peer, usable);
        _options.Log?.Invoke(usable.Count > 0
            ? $"{peer.Short} published {usable.Count} address(es): {string.Join(", ", usable)}"
            : $"no address record found for {peer.Short}");
        return usable;
    }

    private async Task RefreshRedialAsync(PeerId id, Redial redial)
    {
        try
        {
            var fresh = await LookupRecordAsync(id, _cts.Token).ConfigureAwait(false);
            if (_peers.ContainsKey(id)) return;
            _ = TryListedRelayAsync(id, _cts.Token);
            if (fresh.Count == 0) return;
            redial.EndPoint = fresh[0];
            redial.Next = 0;
            foreach (var ep in fresh) Network.Connect(ep, id);
        }
        catch (OperationCanceledException) { }
    }

    private async Task OutboxLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                long now = Environment.TickCount64;
                foreach (var o in _outbox.Values)
                {
                    PublishDelivery(o);
                    if (o.Queued ? now - o.SentAt > MaxQueuedAgeMs : now - o.SentAt > _options.ResendWindow.TotalMilliseconds)
                    {
                        lock (o) o.Done = true;
                        PublishDelivery(o);     // the last word: there is no more resending, so no more to offer
                        _outbox.TryRemove(o.Id, out _);
                        if (o.Queued) ForgetPendingDirect(o.Id);
                    }
                }
                _peerCache.Save();
                _wakeBook.Save();
                SaveDeliveries();
                long cutoff = now - 600_000;
                foreach (var kv in _seenDirect.Where(kv => kv.Value < cutoff).ToList()) _seenDirect.TryRemove(kv.Key, out _);
                _floodBans.Forget(now);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void ResendTo(PeerState peer, Func<Outgoing, bool> applies, Func<Outgoing, Wire> build)
    {
        foreach (var o in _outbox.Values)
        {
            if (!applies(o)) continue;
            lock (o)
            {
                // Only people who were meant to get it. Newcomers learn older messages through history sync, if enabled.
                if (o.Last?.State == DeliveryState.Delivered || o.Acked.Contains(peer.Id) || (!o.Queued && !o.Targets.Contains(peer.Id))) continue;
                if (o.Queued) o.Targets.Add(peer.Id);
            }
            Send(peer.Connection, build(o));
            PublishDelivery(o);
        }
    }

    internal void RetryMessage(string messageId)
    {
        if (!_outbox.TryGetValue(messageId, out var o)) return;
        List<PeerId> pending;
        lock (o)
        {
            o.SentAt = Environment.TickCount64;
            pending = o.Targets.Where(t => !o.Acked.Contains(t)).ToList();
        }
        foreach (var id in pending)
            if (_peers.TryGetValue(id, out var peer))
                Send(peer.Connection, o.Room != null
                    ? new Wire { Type = Wire.Message, Room = RefTo(o.Room, peer), Msgs = new[] { o.Signed! } }
                    : o.DirectWire!);
        PublishDelivery(o);
    }

    private void OnAck(PeerState peer, Wire wire)
    {
        if (wire.Have == null) return;
        ChatRoom? room = null;
        if (wire.Room != null && (room = ResolveRoom(peer, wire.Room)) == null) return;
        foreach (var id in wire.Have.Take(200))
        {
            if (!_outbox.TryGetValue(id, out var o)) continue;
            if (room != null ? o.Room != room : o.DirectPeer != peer.AccountId && o.DirectPeer != peer.Id) continue;
            // Another of your devices confirming a room message is not the message reaching someone.
            if (room != null && IsOwnDevice(peer)) continue;
            lock (o) { o.Targets.Add(peer.Id); o.Acked.Add(peer.Id); }
            if (o.Queued) ForgetPendingDirect(o.Id);
            PublishDelivery(o);
        }
    }

    private long _lastTimestamp;

    private long NextTimestamp()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        while (true)
        {
            long last = Interlocked.Read(ref _lastTimestamp);
            long next = Math.Max(now, last + 1);
            if (Interlocked.CompareExchange(ref _lastTimestamp, next, last) == last) return next;
        }
    }

    /// <summary>How many of the newest messages of each channel are read when a room is opened; earlier ones are read as they are scrolled to.</summary>
    public const int InitialHistoryPerChannel = 100;

    private bool IsShown(ChatRoom room, StoredMessage m) =>
        m.Chan != RoomChannels.StartMarker && !IsBlocked(new PeerId(m.From)) && !IsBannedIn(room, new PeerId(m.From)) && !IsMessageDeleted(room, m) && !Disappearing.IsExpired(m);

    private static readonly TimeSpan SweepGap = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Removes the messages of <paramref name="room"/> whose timer has run out (see <see cref="Disappearing"/>) from the store, with the reactions on them and the pictures only they
    /// showed, and tells the room so they leave the screen (<see cref="ChatRoom.MessagesExpired"/>). Returns how many messages went.
    /// </summary>
    internal int PurgeExpired(ChatRoom room, TimeSpan minGap = default)
    {
        var gone = room.History.PurgeExpired(minGap);
        if (gone.Count == 0) return 0;
        ReleasePictureFiles(gone.Select(m => Attachment.TryParse(m.Text, out var a, out _) ? a.Hash : null).OfType<string>().Distinct().ToList());
        ReleaseFileOffers(gone.Select(m => m.Text));
        room.RaiseExpired(gone.Select(SignedMessage.Key).ToList());
        room.RaiseHistoryChanged();   // the apps already read the history again when it changes
        return gone.Count;
    }

    internal ISet<string> WhichAreShown(ChatRoom room, IReadOnlyCollection<string> keys) =>
        room.History.Find(keys).Where(m => IsShown(room, m)).Select(SignedMessage.Key).ToHashSet();

    // A picture this device does not have (a message read from before it joined, or from a backup that left old pictures out) is fetched from whoever has it.
    private ChatMessage Fetching(ChatMessage shown)
    {
        AutoFetch(shown);
        return shown;
    }

    internal IReadOnlyList<ChatMessage> GetHistory(ChatRoom room)
    {
        PurgeExpired(room);
        return GetHistoryUnpurged(room);
    }

    private IReadOnlyList<ChatMessage> GetHistoryUnpurged(ChatRoom room) =>
        WithEdits(room, room.History.Newest(InitialHistoryPerChannel).Where(m => IsShown(room, m)).Select(m => Fetching(ToChatMessage(room, m, catchUp: false))).ToList());

    /// <summary>
    /// The messages with the words their authors have changed them to (see <see cref="EditTally"/>), marked <see cref="ChatMessage.Edited"/>. One read of the edits for all of them.
    /// A message the edit does not apply to (it is not the author's, or it has an attachment, a file or a poll) is left as it was.
    /// </summary>
    /// <summary>One message by key with its words as edited, or null when it is not held or not shown (deleted, or from someone blocked or banned).</summary>
    internal ChatMessage? GetMessage(ChatRoom room, string key)
    {
        if (!MessageEnvelope.IsKey(key) || room.History.Find(new[] { key }).FirstOrDefault() is not { } m || !IsShown(room, m)) return null;
        return WithEdits(room, new[] { ToChatMessage(room, m, catchUp: false) })[0];
    }

    internal IReadOnlyList<ChatMessage> WithEdits(ChatRoom room, IReadOnlyList<ChatMessage> shown)
    {
        if (shown.Count == 0) return shown;
        var authors = shown.ToDictionary(m => m.Key, m => m.From.Id.Value);
        var found = room.History.ReactionsTo(authors.Keys.ToList()).Where(m => MessageEnvelope.IsEditText(m.Text)).ToList();
        if (found.Count == 0) return shown;
        var edits = EditTally.Build(found.Select(m => (SignedMessage.Key(m), m.From, m.Ts, m.Text)),
            from => IsMyDevice(new PeerId(from)) ? AccountId : AccountOf(new PeerId(from)), key => authors.GetValueOrDefault(key));
        if (edits.Count == 0) return shown;
        return shown.Select(m => edits.TryGetValue(m.Key, out var edit) && CanBeEdited(m) ? Edited(m, edit) : m).ToList();
    }

    // Only the words of a plain message can be replaced; what it carries (a picture, a file, a poll) stays as it was sent.
    internal static bool CanBeEdited(ChatMessage m) =>
        m.Attachment == null && m.File == null && m.Parts is { Poll: null, Reaction: null, Edit: null, Activity: null, Move: null };

    // The new words in the place of the old, with the reply and the names the message had (the edit does not carry them).
    internal static ChatMessage Edited(ChatMessage m, MessageEdit edit)
    {
        var parts = m.Parts;
        string text;
        try { text = MessageEnvelope.Wrap(edit.Body, parts.ReplyTo, parts.Mentions, disappearAfter: parts.DisappearAfter); }
        catch (InvalidOperationException) { return m; }
        return m with { Text = text, Edited = true };
    }

    /// <summary>
    /// Messages of a channel before the one with the key <paramref name="beforeKey"/>, oldest first, up to <paramref name="count"/> of them (fewer when some are
    /// hidden: deleted, or by someone blocked or banned). <see cref="HistoryPage.HasMore"/> says whether there are still earlier ones to read.
    /// </summary>
    internal HistoryPage GetEarlierHistory(ChatRoom room, string? channel, string beforeKey, int count)
    {
        channel = RoomChannels.Normalize(channel);
        string? chan = channel == RoomChannels.DefaultText ? null : channel;
        if (room.History.Find(new[] { beforeKey }).FirstOrDefault() is not { } at) return new HistoryPage(Array.Empty<ChatMessage>(), false);
        long ts = at.Ts;
        string key = beforeKey;
        var shown = new List<ChatMessage>();
        // Hidden messages (a banned person's, say) can fill a whole page, so reading goes on until something can be shown or the history ends.
        for (int round = 0; round < 20; round++)
        {
            var raw = room.History.Before(chan, ts, key, count);
            foreach (var m in raw)
                if (IsShown(room, m)) shown.Add(Fetching(ToChatMessage(room, m, catchUp: false)));
            if (raw.Count < count) { shown.Reverse(); return new HistoryPage(WithEdits(room, shown), false, AtStart: RoomStartOf(room) != null); }
            var last = raw[^1];
            ts = last.Ts;
            key = SignedMessage.Key(last);
            if (shown.Count > 0) { shown.Reverse(); return new HistoryPage(WithEdits(room, shown), true); }
        }
        shown.Reverse();
        return new HistoryPage(WithEdits(room, shown), true);
    }

    /// <summary>
    /// The reactions on the messages with these keys, as the history comes to now (people you blocked or the room banned do not count). Without keys, those on the
    /// messages <see cref="GetHistory"/> returns.
    /// </summary>
    internal ReactionSet GetReactions(ChatRoom room, IReadOnlyCollection<string>? keys = null)
    {
        keys ??= room.History.Newest(InitialHistoryPerChannel).Select(SignedMessage.Key).ToList();
        var reactions = room.History.ReactionsTo(keys).ToList();
        foreach (var m in reactions)
            if (MessageEnvelope.TryReadReaction(m.Text, out var reaction) && reaction.Account != null) LearnAccount(m, reaction);
        return ReactionTally.Build(reactions.Select(m => (SignedMessage.Key(m), m.From, m.Ts, m.Text)),
            // Your own device is yours even when it is a linked one (its id is not the account's, and nothing says so until a certificate is seen).
            from => IsMyDevice(new PeerId(from)) ? AccountId : AccountOf(new PeerId(from)), account => IsBlocked(account) || IsBannedIn(room, account));
    }

    /// <summary>
    /// Replaces the words of one of your own messages. It is a new signed message that names the old one (the old one stays in the history, and replies and reactions stay
    /// on its key); everyone who gets it shows the new words with "(edited)". Anyone who already has the old words may keep them, so this is best effort.
    /// </summary>
    internal string EditMessage(ChatRoom room, string key, string newText, string? channel)
    {
        if (!MessageEnvelope.IsKey(key)) throw new ArgumentException("That is not the key of a message.", nameof(key));
        if (string.IsNullOrWhiteSpace(newText)) throw new ArgumentException("A message needs some words. To remove it, delete it.", nameof(newText));
        var original = room.History.Find(new[] { key }).FirstOrDefault();
        if (original == null) throw new KeyNotFoundException("That message is not held here, so it cannot be changed.");
        if (!IsMyDevice(new PeerId(original.From)) && AccountOf(new PeerId(original.From)) != AccountId) throw new InvalidOperationException("You can only change your own messages.");
        if (!IsShown(room, original)) throw new InvalidOperationException("That message has been deleted.");
        if (!CanBeEdited(ToChatMessage(room, original, catchUp: false))) throw new InvalidOperationException("Only the words of a plain message can be changed.");
        var id = SendRoomMessage(room, MessageEnvelope.WrapEdit(key, newText.Trim()), channel ?? (original.Chan is { Length: > 0 } c ? c : null));
        room.RaiseEdited(key);
        return id;
    }

    private ChatMessage ToChatMessage(ChatRoom room, StoredMessage m, bool catchUp)
    {
        var id = new PeerId(m.From);
        var info = _peers.TryGetValue(id, out var p)
            ? p.Info with { DisplayName = m.Name }
            : new PeerInfo(id, m.Name, null, AccountId: AccountOf(id));
        long ts = m.From == Id.Value ? m.Ts : _clocks.Correct(m.From, m.Ts);
        // Looked at again now, since their key may have been trusted since it arrived.
        bool unverified = m.Unverified && CheckPq(info.Account, SignedMessage.PqPayload(room.Key, m), m.Pq) != PqLevel.Proven;
        return InChannel(BuildMessage(info, room.Name, m.Id, m.Text, DateTimeOffset.FromUnixTimeMilliseconds(ts), catchUp), m.Chan) with { Unverified = unverified };
    }

    // A message whose text carries an attachment description is shown as the caption plus the attachment.
    private static ChatMessage BuildMessage(PeerInfo from, string? room, string id, string text, DateTimeOffset time, bool catchUp = false) =>
        Attachment.TryParse(text, out var attachment, out var caption)
            ? new ChatMessage(from, room, id, caption, time, catchUp, attachment)
            : new ChatMessage(from, room, id, text, time, catchUp);

    private static ChatMessage InChannel(ChatMessage m, string? channel) => m with { Channel = RoomChannels.Normalize(channel) };

    private static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(2);

    private void OnGroupMessage(PeerState peer, ChatRoom room, StoredMessage[] messages, bool live, IReadOnlyDictionary<string, byte[]> keys)
    {
        var received = new List<string>();
        int earlier = 0;
        try { earlier = ProcessGroupMessages(peer, room, messages, live, received, keys: keys); }
        finally
        {
            if (received.Count > 0)
                Send(peer.Connection, new Wire { Type = Wire.Ack, Room = RefTo(room, peer), Have = received.ToArray() });
        }
        if (earlier > 0) room.RaiseEarlierHistory();
    }

    // Returns how many of the messages were earlier history that was asked for (kept, not shown as news).
    private int ProcessGroupMessages(PeerState? peer, ChatRoom room, StoredMessage[] messages, bool live, List<string> received, bool fromMailbox = false,
        IReadOnlyDictionary<string, byte[]>? keys = null)
    {
        int earlier = 0;
        bool newKeys = false;
        foreach (var sent in messages.Take(live ? 1 : 100))
        {
            var m = sent with { Pq = SignedMessage.Trimmed(sent.Pq), Unverified = false };
            if (!IsValidPeerId(m.From)) continue;
            if (m.From == Id.Value) continue;
            if (!SignedMessage.Verify(m, room.Key))
            {
                _options.Log?.Invoke($"dropped a message from {new PeerId(m.From).Short} in '{room.Name}': bad signature, or its clock is more than 5 minutes ahead of ours");
                continue;
            }
            var author = AccountOf(new PeerId(m.From));
            var level = CheckPq(author, SignedMessage.PqPayload(room.Key, m), m.Pq, keys, out bool wrong);
            if (wrong)
            {
                _options.Log?.Invoke($"dropped a message from {author.Short} in '{room.Name}': its post-quantum signature is wrong");
                continue;
            }
            // Without the signature expected of them it is kept, since it may only have passed through an earlier version, and marked.
            if (level == PqLevel.Refused) m = m with { Unverified = true };
            received.Add(m.Id);
            // Acknowledged so the sender stops trying, but a banned author's message, or one an admin deleted, goes no further.
            if (IsBannedIn(room, new PeerId(m.From)) || IsMessageDeleted(room, m) || IsFromRevoked(new PeerId(m.From), m.Ts)) continue;
            if (live) _clocks.Observe(m.From, m.Ts, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            bool fresh = live && m.Ts >= DateTimeOffset.UtcNow.Subtract(LiveWindow).ToUnixTimeMilliseconds();
            // From a mailbox: a message from the last few minutes is news (it is how a device that was asleep hears), an older one is shown as missed.
            if (fromMailbox) fresh = m.Ts >= DateTimeOffset.UtcNow.Subtract(MailboxFreshWindow).ToUnixTimeMilliseconds();
            NoteMember(room, new PeerId(m.From), m.Name, m.Ts);
            if (!room.History.TryAdd(m))
            {
                if (level == PqLevel.Proven) room.History.SetVerified(m);
                continue;
            }
            if (keys != null) newKeys |= KeepPqKeys(author, m.Pq, keys);
            // Earlier history that was asked for is kept and read when it is scrolled to: it is not news, so it is not announced or shown as it arrives.
            if (!live && !fromMailbox && Environment.TickCount64 < room.BackfillUntil && m.Ts <= room.BackfillBefore)
            {
                earlier++;
                if (!IsBlocked(new PeerId(m.From)) && !MessageEnvelope.IsReactionText(m.Text)) AutoFetch(ToChatMessage(room, m, catchUp: true));
                continue;
            }
            // A room's start record is kept (and passed on) but is no message: it is not shown, announced or counted.
            if (m.Chan == RoomChannels.StartMarker)
            {
                if (fresh && live && peer != null) ForwardToMembers(peer, room, m);
                continue;
            }
            // A blocked author's message is kept (so it is not asked for again) but never shown or downloaded.
            if (!IsBlocked(new PeerId(m.From)))
            {
                _options.Log?.Invoke($"message from {new PeerId(m.From).Short} in '{room.Name}' via {peer?.Id.Short ?? "the mailbox"}{(fresh ? "" : " (catch-up)")}");
                var shown = ToChatMessage(room, m, catchUp: !fresh);
                if (!MessageEnvelope.IsEditText(m.Text)) shown = WithEdits(room, new[] { shown })[0];
                room.RaiseMessage(shown);
                AutoFetch(shown);
            }
            if (fresh && live && peer != null) ForwardToMembers(peer, room, m);
        }
        if (newKeys) SavePqKeys();
        return earlier;
    }

    private void ForwardToMembers(PeerState from, ChatRoom room, StoredMessage m) =>
        Relay(from, room, m.From, reference => new Wire { Type = Wire.Message, Room = reference, Msgs = new[] { m } });

    private void Relay(PeerState from, ChatRoom room, string authorId, Func<string, Wire> build, Func<PeerState, bool>? only = null)
    {
        var skip = from.Links(room.Key);
        if (room.MemberStates.TryGetValue(new PeerId(authorId), out var author))
            foreach (var kv in author.Links(room.Key)) skip[kv.Key] = kv.Value;

        foreach (var member in room.MemberStates.Values)
        {
            if (member.Id == from.Id || member.Id.Value == authorId || skip.ContainsKey(member.Id.Value) || only?.Invoke(member) == false) continue;
            Send(member.Connection, build(RefTo(room, member)));
        }
    }

    private void SendLinks(ChatRoom room)
    {
        var direct = room.MemberStates.Values
            .Select(s => new WirePeer { Id = s.Id.Value, Name = s.Name, Cld = _cloudDevices.ContainsKey(s.Id.Value) ? true : null, Vb = s.TakesVoiceBeats ? true : null, Vp = s.TakesVoicePairs ? true : null })
            .ToArray();
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire
            {
                Type = Wire.Links, Room = RefTo(room, member), Deg = People(_peers.Values),
                Peers = direct.Where(p => p.Id != member.Id.Value).ToArray(),
            });
    }

    private TimeSpan PresenceLifetime => _options.PresenceInterval * 3;

    private readonly object _beaconGate = new();

    // The status is read and the time taken together, so a beacon made a moment before a status was set can never carry a later time than the one that announces it.
    private StoredPresence OwnBeacon(ChatRoom room)
    {
        lock (_beaconGate)
        {
            var status = MyStatus;
            return SignedPresence.Create(_identity, room.Key, DisplayName, NextTimestamp(), gone: false, status);
        }
    }

    private void SendPresence(ChatRoom room)
    {
        var beacon = OwnBeacon(room);
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire { Type = Wire.Presence, Room = RefTo(room, member), Pres = new[] { beacon } });
    }

    private void SendPresenceTo(ChatRoom room, PeerState peer, bool includeCache)
    {
        var beacons = new List<StoredPresence> { OwnBeacon(room) };
        if (includeCache)
        {
            long cutoff = Environment.TickCount64 - (long)PresenceLifetime.TotalMilliseconds;
            lock (room.IndirectGate)
                beacons.AddRange(room.Presence.Values.Where(e => !e.Beacon.Gone && e.SeenAt >= cutoff && e.Beacon.From != peer.Id.Value)
                    .Take(63).Select(e => e.Beacon));
        }
        Send(peer.Connection, new Wire { Type = Wire.Presence, Room = RefTo(room, peer), Pres = beacons.ToArray() });
    }

    private void OnPresence(PeerState peer, ChatRoom room, StoredPresence[] beacons)
    {
        bool changed = false;
        foreach (var sent in beacons.Take(64))
        {
            bool statusChanged = false;
            if (!IsValidPeerId(sent.From) || sent.From == Id.Value || !SignedPresence.Verify(sent, room.Key)) continue;
            var b = SignedPresence.Trusted(sent, room.Key);   // a status nobody signed for is dropped, the person still counts as online
            if (LearnAccount(b)) changed = true;
            var id = new PeerId(b.From);
            lock (room.IndirectGate)
            {
                if (room.Presence.TryGetValue(id, out var old) && old.Beacon.Ts >= b.Ts)
                {
                    if (old.Beacon.Ts == b.Ts) NoteHolder(room, "pres", b.From, b.Ts, peer.Id.Value);
                    continue;
                }
                if (room.Presence.Count >= 1000 && !room.Presence.ContainsKey(id)) continue;
                // Looked at under the lock that forgetting everyone takes when the secret is replaced, so none slips in behind it.
                if (SaidBeforeBeingLeftOut(room, id, b.Ts)) continue;
                statusChanged = StatusDiffers(old?.Beacon, b);
                room.Presence[id] = new PresenceEntry(b, Environment.TickCount64);
            }
            if (statusChanged) StatusSeen?.Invoke(AccountOf(id));
            NoteMember(room, id, b.Name);
            changed = true;
            RelayOnce(peer, room, "pres", b.From, b.Ts, reference => new Wire { Type = Wire.Presence, Room = reference, Pres = new[] { b } });
        }
        if (changed) RefreshIndirect(room);
    }

    private void RefreshIndirect(ChatRoom room)
    {
        var joined = new List<PeerInfo>();
        var left = new List<PeerInfo>();
        var renamed = new List<PeerInfo>();
        lock (room.IndirectGate)
        {
            var reachable = new Dictionary<PeerId, string>();
            // A member's own signed announcement of their name beats what a neighbour says, which can be out of date after a rename.
            long cutoff = Environment.TickCount64 - (long)PresenceLifetime.TotalMilliseconds;
            foreach (var (id, entry) in room.Presence)
                if (!entry.Beacon.Gone && entry.SeenAt >= cutoff && id != Id && !room.MemberStates.ContainsKey(id) && !_removedHere && !IsBlocked(id) && !IsRevoked(id) && !IsBannedIn(room, id))
                    reachable.TryAdd(id, entry.Beacon.Name);
            foreach (var member in room.MemberStates.Values)
                foreach (var kv in member.Links(room.Key))
                {
                    var id = new PeerId(kv.Key);
                    if (id != Id && !room.MemberStates.ContainsKey(id) && !_removedHere && !IsBlocked(id) && !IsRevoked(id) && !IsBannedIn(room, id)) reachable.TryAdd(id, kv.Value);
                }

            foreach (var id in room.Indirect.Keys.ToList())
                if (!reachable.ContainsKey(id) && room.Indirect.TryRemove(id, out var gone) && !room.MemberStates.ContainsKey(id)) left.Add(gone);
            foreach (var (id, name) in reachable)
            {
                var info = new PeerInfo(id, name, null, IsRelayed: true, AccountId: AccountOf(id));
                if (room.Indirect.TryAdd(id, info)) joined.Add(info);
                else
                {
                    if (room.Indirect.TryGetValue(id, out var before) && before.DisplayName != name) renamed.Add(info);
                    room.Indirect[id] = info;
                }
            }
        }
        foreach (var p in left) room.RaiseLeft(p);
        foreach (var p in joined) room.RaiseJoined(p);
        foreach (var p in renamed) room.RaiseRenamed(p);
    }

    private void AfterMembershipChange(ChatRoom room)
    {
        SendLinks(room);
        RefreshIndirect(room);
    }

    private void OnSyncRequest(PeerState peer, ChatRoom room, string[] have)
    {
        // One reply every few seconds per person and room; a new secret starts afresh, since people ask again as soon as they have switched.
        if (!_options.SyncHistory || !peer.TryStartServing($"{room.Key}:{room.Epoch}")) return;
        var missing = room.History.Missing(new HashSet<string>(have), cap: 500);
        for (int i = 0; i < missing.Count; i += 20)
            Send(peer.Connection, new Wire { Type = Wire.History, Room = RefTo(room, peer), Msgs = missing.Skip(i).Take(20).ToArray() });
    }

    private void OnPeerEntersRoom(PeerState peer, ChatRoom room)
    {
        // Someone the admins banned is not a member as far as we are concerned: nothing is sent to them or taken from them, but the ban itself.
        if (IsBannedIn(room, peer.Id) || IsBannedIn(room, peer.AccountId)) { TellOfBan(room, peer); return; }
        if (!room.MemberStates.TryAdd(peer.Id, peer)) return;
        NoteMember(room, peer.Id, peer.Name);
        LogPeerEvent(peer.Id, $"{peer.Id.Short} entered room '{room.Name}'");
        if (!peer.Connection.IsRelayed) _peerCache.Remember(room.Key, peer.Id, peer.Connection.RemoteEndPoint);
        NoteWakeAddress(peer, room);

        var others = room.MemberStates.Values.Where(m => m.Id != peer.Id && !m.Connection.IsRelayed).ToList();
        if (_options.TargetConnections > 0)
        {
            others = others.Where(o => o.Degree < _options.TargetConnections).OrderBy(_ => Random.Shared.Next())
                .Take(Math.Max(1, _options.IntroductionsPerJoin)).ToList();
            if (peer.Degree >= _options.TargetConnections) others.Clear();
        }
        if (others.Count > 0 && !peer.Connection.IsRelayed)
        {
            Send(peer.Connection, new Wire { Type = Wire.Introduce, Room = RefTo(room, peer), Peers = others.Select(ToWirePeer).ToArray() });
            foreach (var other in others)
                Send(other.Connection, new Wire { Type = Wire.Introduce, Room = RefTo(room, other), Peers = new[] { ToWirePeer(peer) } });
        }
        bool wasIndirect = room.Indirect.TryRemove(peer.Id, out _);
        if (!wasIndirect) room.RaiseJoined(peer.Info);
        AfterMembershipChange(room);
        SendPresenceTo(room, peer, includeCache: true);
        SendVoiceStateTo(room, peer);
        SendSoundsTo(room, peer);
        SendGifsTo(room, peer);
        SendPinsTo(room, peer);
        SendPlaylistTo(room, peer);
        BackfillOwnPq(room);
        SendRolesTo(room, peer);
        SendModsTo(room, peer);
        SendChannelsTo(room, peer);
        SendMediaAnnouncesTo(room, peer);
        ResendTo(peer, o => o.Room == room, o => new Wire { Type = Wire.Message, Room = RefTo(room, peer), Msgs = new[] { o.Signed! } });

        if (_options.SyncHistory)
        {
            peer.HistoryExpectedUntil = Environment.TickCount64 + 60_000;
            room.SyncRequestedAt = Environment.TickCount64;
            Send(peer.Connection, new Wire { Type = Wire.Sync, Room = RefTo(room, peer), Have = room.History.Keys() });
        }
    }

    private static WirePeer ToWirePeer(PeerState p) => new() { Id = p.Id.Value, EndPoint = p.Connection.RemoteEndPoint.ToString(), Sym = p.StrictRouter ? true : null };

    public async Task<DirectChat> ConnectAsync(IPEndPoint endPoint, PeerId? expected = null, CancellationToken ct = default)
    {
        Start();
        _pinned[endPoint.ToString()] = 0;
        if (expected is { } pin) _pinned[pin.Value] = 0;
        var conn = Network.Connect(endPoint, expected);
        await conn.WhenEstablished.WaitAsync(ct).ConfigureAwait(false);
        // The connection is up a moment before the chat layer has registered it; wait so sending works at once.
        var id = conn.RemoteId!.Value;
        for (int i = 0; i < 100 && !_peers.ContainsKey(id); i++) await Task.Delay(20, ct).ConfigureAwait(false);
        return GetDirectChat(conn.RemoteAccount ?? id);
    }

    public async Task<DirectChat> OpenDirectChatAsync(PeerId peer, CancellationToken ct = default)
    {
        if (IsNotesChat(peer)) return NotesChat;
        Start();
        _pinned[peer.Value] = 0;
        var topic = Topics.ForPeer(peer);
        int rounds = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (HasDevicesOf(peer)) return GetDirectChat(peer);

            // A search can return hundreds of addresses; try a limited number, skipping ones tried a moment ago.
            long now = Environment.TickCount64;
            // The peer's own address record (if it published one) is the best lead, so ask for it alongside the topic search.
            // It can take a while on the real network, so it runs on its own and is dialed whenever it arrives.
            var recordTask = LookupRecordCachedAsync(peer, ct);
            var recordConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                var recorded = await recordTask.ConfigureAwait(false);
                long at = Environment.TickCount64;
                var started = new List<Task>();
                foreach (var ep in recorded.Where(ep => at - _directDialed.GetValueOrDefault(ep.ToString()) > 10_000))
                {
                    _directDialed[ep.ToString()] = at;
                    started.Add(Network.Connect(ep, peer).WhenEstablished);
                }
                if (started.Count > 0 && (await Task.WhenAny(started).ConfigureAwait(false)).IsCompletedSuccessfully) recordConnected.TrySetResult();
            }, ct);
            // Once the direct attempts have had their turn: they may have listed a friend to go through.
            if (rounds++ > 0) _ = TryListedRelayAsync(peer, ct);
            var found = await Discovery.FindPeersAsync(topic, ct).ConfigureAwait(false);
            var attempts = found
                .Where(IsSomeoneElse)
                .Where(ep => now - _directDialed.GetValueOrDefault(ep.ToString()) > 10_000)
                .OrderBy(_ => Random.Shared.Next())
                .Take(MaxDirectDials)
                .Select(ep => { _directDialed[ep.ToString()] = now; return Network.Connect(ep, peer).WhenEstablished; })
                .Cast<Task>()
                .ToList();
            attempts.Add(recordConnected.Task);
            attempts.Add(Task.Delay(TimeSpan.FromSeconds(3), ct));
            await Task.WhenAny(attempts).ConfigureAwait(false);
        }
    }

    public DirectChat GetDirectChat(PeerId peer) => _directChats.GetOrAdd(peer, id => new DirectChat(this, id));

    // A person can be reached on several devices; the direct path is the best one to show.
    internal PeerInfo? GetPeerInfo(PeerId person) =>
        DevicesOf(person).OrderBy(s => s.Connection.IsRelayed).ThenBy(s => s.Id.Value, StringComparer.Ordinal).FirstOrDefault()?.Info;

    // Goes to every device of the person that is connected; "delivered" means all of those confirmed it.
    internal string SendDirectMessage(PeerId peer, string text)
    {
        if (IsNotesChat(peer)) return SendNote(text);
        var devices = DevicesOf(peer);
        var recipient = AccountOf(peer);
        // Nobody of theirs is connected: a conversation that exists keeps the message until one is; a first message has to wait for a connection.
        if (devices.Count == 0 && !HasDirectConversation(recipient)) throw new InvalidOperationException($"Not connected to {peer.Short}.");
        var wire = NewMessage(text, room: null);
        NoteOwnFileOffer(text, wire.Ts, ChatMessage.KeyOf(Id, wire.Id!));
        var proof = DirectProof.Create(_identity, recipient, wire.Id!, wire.Ts, text);
        wire.Pub = proof.Pub;
        wire.Acct = proof.Acct.Length > 0 ? proof.Acct : null;
        wire.Cert = proof.Cert.Length > 0 ? proof.Cert : null;
        wire.Sig = proof.Sig;
        if (SignMessages) wire.Dsg = SignPq(DirectProof.Payload(recipient, _identity.Id, wire.Id!, wire.Ts, text));
        var outgoing = new Outgoing(wire.Id!) { DirectPeer = devices.Count == 0 ? recipient : peer, DirectWire = wire, SentAt = Environment.TickCount64, Disappears = MessageEnvelope.Parse(text).DisappearAfter != null };
        foreach (var device in devices) outgoing.Targets.Add(device.Id);
        _outbox[wire.Id!] = outgoing;
        if (devices.Count == 0) QueueDirect(outgoing, recipient);
        foreach (var device in devices) Send(device.Connection, wire);
        QueueDirectForMailbox(devices, recipient, wire, proof);
        PublishDelivery(outgoing);
        if (devices.Count == 0) WakeAbsentDirect(recipient);
        RecordDirect(new DirectRecord(wire.Id!, recipient.Value, GetPeerInfo(peer)?.DisplayName ?? DirectNameOf(peer) ?? peer.Short, true, wire.Ts, text,
            proof.Pub, proof.Acct, proof.Cert, proof.Sig, wire.Ts, wire.Dsg), mirror: true);
        return wire.Id!;
    }

    private void OnConnectionEstablished(PeerConnection conn)
    {
        LearnAccount(conn);
        if (conn.IsPostQuantum) ForgetRefused(conn.RemoteId!.Value);   // it has updated
        if (IsBlocked(conn.RemoteId!.Value)) { conn.Close(notifyPeer: true); return; }
        if (_removedHere) { conn.Close(notifyPeer: true); return; }
        if (IsRevoked(conn.RemoteId!.Value))
        {
            SendRevocations(conn);   // so that the app on it learns that it is out
            CloseSoon(conn);
            return;
        }
        if (_floodBans.IsBanned(conn.RemoteId!.Value, Environment.TickCount64, out var banLeft))
        {
            _options.Log?.Invoke($"refusing {conn.RemoteId.Value.Short}: it was disconnected for flooding, {banLeft.TotalSeconds:0} s of the ban are left");
            conn.Close(notifyPeer: true);
            return;
        }
        var state = new PeerState(conn);
        bool isNew = !_peers.TryGetValue(state.Id, out var previous);
        CountConnectionMade(conn, previous?.Connection);
        if (_candidates.TryGetValue(conn.RemoteEndPoint.ToString(), out var dialed)) { dialed.Failures = 0; dialed.NextDial = 0; }
        // The hello must be the first thing on the connection, so send it before anyone can find the state and write to it.
        Send(conn, new Wire { Type = Wire.Hello, Name = DisplayName, Deg = People(_peers.Values) + (isNew ? 1 : 0), Rly = IsRelayCapable, Sym = HasStrictRouter ? true : null, Dec = (int)ScreenDecodes, Wake = _wakeAddress, Fr = IsFriend(state) && !conn.IsRelayed ? FriendRelayOffer?.ToString() : null, Cld = MailboxEnabled ? true : null, Sg = true, Vb = ShortVoiceStates ? true : null, Zp = CompressMessages ? true : null, Vp = PairedVoice ? true : null, Cmp = true, Ctl = true, Rooms = _rooms.Values.Select(r => RefTo(r, state)).ToArray() });
        _peers[state.Id] = state;
        CloseIfSilent(state);
        foreach (var room in _rooms.Values)
            if (room.MemberStates.ContainsKey(state.Id)) room.MemberStates[state.Id] = state;
        // On the shared TURN server? Look for a member who can carry this connection instead (checked after the delay, once we know).
        // Through the shared server: move off it, to a member who introduced them or a friend they list.
        if (!conn.IsRelayed && ((_turn != null && _introducedVia.ContainsKey(state.Id)) || IsOnSharedServer(conn))) ScheduleRelayFallback(state.Id);
        LogPeerEvent(state.Id, isNew
            ? $"connected to {state.Id.Short} at {conn.RemoteEndPoint}"
            : $"switched to a new connection to {state.Id.Short} at {conn.RemoteEndPoint}");
    }

    // An outgoing attempt that nobody answered. Back off further each time, so addresses that are dead (old
    // announcements, other people's NAT mappings) stop using up the dial budget.
    private void OnConnectFailed(IPEndPoint endPoint, string? reason)
    {
        if (!_candidates.TryGetValue(endPoint.ToString(), out var c) || IsConnectedTo(endPoint)) return;
        c.Failures++;
        long wait = Math.Min(RedialMs << Math.Min(c.Failures, 6), 10 * 60_000);
        c.NextDial = Environment.TickCount64 + wait;
        _options.Log?.Invoke($"could not connect to {endPoint}: {reason ?? "no answer"}; trying again in {wait / 1000}s");
    }

    private void OnConnectionClosed(PeerConnection conn)
    {
        var id = conn.RemoteId!.Value;
        if (!_peers.TryGetValue(id, out var state) || !ReferenceEquals(state.Connection, conn)) return;
        if (!_peers.TryRemove(new KeyValuePair<PeerId, PeerState>(id, state))) return;
        LogPeerEvent(id, $"disconnected from {id.Short} at {conn.RemoteEndPoint}: connection {conn.CloseReason ?? "closed"}");
        ForgetFriendOffer(id);
        // They closed it on purpose, most often for having enough connections already: that is not someone we cannot reach.
        bool turnedAwayBefore = TurnedUsAway(id);
        if (conn.ClosedByRemote && _options.TargetConnections > 0 && !IsFriend(state)) _turnedAway[id] = Environment.TickCount64 + BackoffMs;

        foreach (var room in _rooms.Values)
        {
            if (!room.MemberStates.TryRemove(id, out var gone)) continue;
            string? name = null;
            lock (room.IndirectGate)
            {
                foreach (var other in room.MemberStates.Values)
                    if (other.Links(room.Key).TryGetValue(id.Value, out name)) break;
                if (name == null && room.Presence.TryGetValue(id, out var entry) && !entry.Beacon.Gone
                    && entry.SeenAt >= Environment.TickCount64 - (long)PresenceLifetime.TotalMilliseconds)
                    name = entry.Beacon.Name;
                if (name != null && !_removedHere && !IsRevoked(id)) room.Indirect[id] = gone.Info with { EndPoint = null, IsRelayed = true };
            }
            if (name == null) room.RaiseLeft(gone.Info);
            AfterMembershipChange(room);
        }
        MediaPeerGone(id);
        FileSwarmPeerGone(id);
        PeerDisconnected?.Invoke(state.Info);
        if (!conn.IsRelayed && !IsBackedOff(id.Value, Environment.TickCount64) && !IsBlocked(id) && !_cts.IsCancellationRequested)
            _redial[id] = new Redial(conn.RemoteEndPoint) { Next = Environment.TickCount64 + FirstRedialMs(state, turnedAwayBefore), Optional = _options.TargetConnections > 0 && !IsFriend(state) };
        if (conn.IsRelayed) ScheduleRelayFallback(id, immediate: true);
        if (_introducedVia.ContainsKey(id) || conn.IsRelayed) ScheduleRelayFallback(id);
    }

    private void OnChatData(PeerConnection conn, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        if (!reliable || conn.RemoteId is not { } id) return;
        if (!_peers.TryGetValue(id, out var peer))
        {
            _options.Log?.Invoke($"chat data from {id.Short} arrived before the connection was registered");
            return;
        }

        var rate = peer.Rate(_options.Limits);
        if (!rate.AdmitFrame(data.Length)) { Dropped(peer, rate, "sent too much"); return; }

        Wire? wire;
        byte[]? inflated = null;
        try
        {
            var json = data.Span;
            if (json.Length > 1 && json[0] == CompressedFrame)
            {
                // The size it grows to is counted against the sender too, and capped.
                inflated = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxInflatedBytes);
                if (!System.IO.Compression.BrotliDecoder.TryDecompress(json[1..], inflated, out int n) || !rate.AdmitBytes(n))
                {
                    _options.Log?.Invoke($"unreadable or oversized compressed chat data from {id.Short}");
                    return;
                }
                json = inflated.AsSpan(0, n);
            }
            wire = JsonSerializer.Deserialize<Wire>(json, Json);
        }
        catch (JsonException ex)
        {
            _options.Log?.Invoke($"unreadable chat data from {id.Short}: {ex.Message}");
            return;
        }
        finally { if (inflated != null) System.Buffers.ArrayPool<byte>.Shared.Return(inflated); }
        if (wire == null) return;

        switch (wire.Type)
        {
            case Wire.Hello:
                bool first = peer.Name == null;
                peer.Name = CleanName(wire.Name) is { Length: > 0 } helloName ? helloName : peer.Id.Short;
                peer.SetRooms((wire.Rooms ?? Array.Empty<string>()).Where(r => r.Length <= 128).Take(256));
                peer.Degree = wire.Deg;
                peer.CanRelay = wire.Rly;
                peer.StrictRouter = wire.Sym == true;
                ConsiderPunch(peer);
                if (wire.Fr != null) OnFriendRelayOffer(peer, wire.Fr);
                NoteDecodes(peer.Id, wire.Dec);
                peer.TakesContentPq = wire.Sg == true;
                peer.TakesVoiceBeats = wire.Vb == true;
                peer.TakesCompressed = wire.Zp == true;
                peer.TakesVoicePairs = wire.Vp == true;
                peer.Companion = wire.Cmp == true;
                peer.Controllable = wire.Ctl == true;
                peer.WakeUrl = CleanWake(wire.Wake);
                NoteCloudDevice(peer.Id, wire.Cld == true);
                LogPeerEvent(peer.Id, $"hello from {peer.Id.Short} ({peer.Name}): declares {wire.Rooms?.Length ?? 0} room(s); we are in {_rooms.Count}");
                if (first && !EnforceCap(peer)) break;
                if (first) PeerConnected?.Invoke(peer.Info);
                if (first && IsSibling(peer)) { SendAccountState(peer); SendRosters(peer); SendDirectSync(peer); SendViewing(peer); SendWatches(peer); TellNewDeviceAboutVoice(peer); }
                if (first) SendDmKeyIfKnown(peer);
                if (first) SendPqProof(peer);
                // Direct messages still waiting go now and not before: the hello says whether they may carry their post-quantum signatures.
                if (first) ResendTo(peer, o => o.DirectPeer == peer.AccountId || o.DirectPeer == peer.Id, o => o.DirectWire!);
                if (first) SendAvatars(peer);
                if (first) SendRevocations(peer.Connection);
                if (first) SendProfiles(peer);
                if (first) SendReadReceiptOnConnect(peer);
                foreach (var room in _rooms.Values)
                    if (peer.Declares(RefFrom(room, peer))) OnPeerEntersRoom(peer, room);
                OfferRekeyTo(peer);
                break;

            case Wire.Avatar when wire.Avs != null:
                OnAvatarClaims(peer, wire.Avs, ReadPqKeys(wire.PqK));
                break;

            case Wire.Revocation when wire.Rvs != null:
                OnRevocations(peer, wire.Rvs, ReadPqKeys(wire.PqK));
                break;

            case Wire.Profile when wire.Pfs != null:
                OnProfileClaims(peer, wire.Pfs, ReadPqKeys(wire.PqK));
                break;

            case Wire.AvatarGet when wire.AvIds != null:
                OnAvatarGet(peer, wire.AvIds);
                break;

            case Wire.AvatarData when wire.AvBlobs != null:
                OnAvatarData(peer, wire.AvBlobs);
                break;

            case Wire.Account when wire.Entries != null:
                OnAccountEntries(peer, wire.Entries);
                break;

            case Wire.View:
                OnViewing(peer, wire);
                break;

            case Wire.VoiceWatch when wire.Room != null && wire.On != null && IsSibling(peer) && ResolveRoom(peer, wire.Room) is { } watchedRoom:
                OnVoiceWatch(peer, watchedRoom, wire.On == true);
                break;

            case Wire.VoiceCommand when wire.Room != null && wire.Id != null && wire.Text != null && IsSibling(peer) && ResolveRoom(peer, wire.Room) is { } commandRoom:
                OnVoiceCommand(peer, commandRoom, wire);
                break;

            case Wire.VoiceAck when wire.Id != null && wire.Text != null && IsSibling(peer):
                OnVoiceAck(peer, wire.Id, wire.Text);
                break;

            case Wire.VoiceFeed when wire.Room != null && wire.Text != null && IsSibling(peer) && ResolveRoom(peer, wire.Room) is { } fedRoom:
                OnVoiceFeed(peer, fedRoom, wire.Text, wire.Have, wire.Ptt == true, wire.Mix);
                break;

            case Wire.Direct when wire.Dm != null:
                OnDirectRecords(peer, wire.Dm, wire.Cu == true, ReadPqKeys(wire.PqK));
                break;

            case Wire.DirectBack:
                OnDirectBack(peer, wire);
                break;

            case Wire.Cloud when peer.Name != null:
                NoteCloudDevice(peer.Id, wire.Cld == true);
                break;

            case Wire.ControlGet:
                OnControlGet(peer);
                break;

            case Wire.PqIdentity when wire.Pq != null:
                OnPqProof(peer, wire.Pq);
                break;

            case Wire.DmKey when wire.Text is { Length: <= 64 }:
                OnDmKey(peer, wire.Text);
                break;
            case Wire.DmKey2 or Wire.DmKey2Taken when wire.Text is { Length: <= 64 }:
                OnDmKey2(peer, wire.Text, answer: wire.Type == Wire.DmKey2Taken);
                break;

            case Wire.Roster when wire.Id != null && wire.Ros != null:
                OnRoster(peer, wire.Id, wire.Ros, wire.On == true);
                break;

            case Wire.DirectSync when wire.Have != null:
                OnDirectSync(peer, wire.Have);
                break;

            case Wire.NotesRemoved when wire.Have != null:
                OnNotesRemoved(peer, wire.Have);
                break;

            case Wire.Media when wire.Room != null && ResolveRoom(peer, wire.Room) is { } mediaRoom && mediaRoom.MemberStates.ContainsKey(peer.Id):
                if (wire.Ann != null) OnMediaAnnounce(peer, mediaRoom, wire.Ann);
                if (wire.Mx != null) OnMediaControl(peer, mediaRoom, wire.Mx);
                break;

            case Wire.Punch when wire.Pm != null:
                OnPunch(peer, wire.Pm);
                break;

            case Wire.Caps when wire.Fr != null:
                OnFriendRelayOffer(peer, wire.Fr);
                break;

            case Wire.Caps when wire.Rly != null:
                peer.CanRelay = wire.Rly;
                if (wire.Sym != null) { peer.StrictRouter = wire.Sym == true; ConsiderPunch(peer); }
                // A member that can now relay may be the way to someone we could not reach.
                foreach (var target in _introducedVia.Where(kv => kv.Value.ContainsKey(peer.Id)).Select(kv => kv.Key).ToList())
                    if (wire.Rly == true && WantsPeerRelay(target)) ScheduleRelayFallback(target);
                break;

            case Wire.Caps when wire.Dec != null:
                NoteDecodes(peer.Id, wire.Dec);
                break;

            case Wire.Caps when wire.Wake != null:
                OnWakeAddress(peer, wire.Wake);
                break;

            case Wire.Rename when wire.Name != null:
                OnRenamed(peer, wire.Name);
                break;

            case Wire.Ack:
                OnAck(peer, wire);
                break;

            case Wire.Join when wire.Room != null:
                peer.AddRoom(wire.Room);
                if (ResolveRoom(peer, wire.Room) is { } joined) OnPeerEntersRoom(peer, joined);
                break;

            case Wire.Leave when wire.Room != null:
                peer.RemoveRoom(wire.Room);
                if (ResolveRoom(peer, wire.Room) is { } left && left.MemberStates.TryRemove(peer.Id, out _))
                {
                    peer.ClearLinks(left.Key);
                    left.RaiseLeft(peer.Info);
                    AfterMembershipChange(left);
                }
                break;

            case Wire.Links when wire.Room != null && wire.Peers != null
                                 && ResolveRoom(peer, wire.Room) is { } linkRoom && linkRoom.MemberStates.ContainsKey(peer.Id):
                var links = new Dictionary<string, string>();
                var (takeBeats, takePairs) = (new HashSet<string>(), new HashSet<string>());
                foreach (var p in wire.Peers.Take(256))
                    if (IsValidPeerId(p.Id) && p.Id != peer.Id.Value)
                    {
                        if (p.Cld == true) NoteCloudDevice(new PeerId(p.Id), true);
                        if (p.Vb == true) takeBeats.Add(p.Id);
                        if (p.Vp == true) takePairs.Add(p.Id);
                        links[p.Id] = string.IsNullOrWhiteSpace(p.Name) ? new PeerId(p.Id).Short : p.Name.Length > 64 ? p.Name[..64] : p.Name;
                    }
                peer.SetLinks(linkRoom.Key, links, takeBeats, takePairs);
                if (wire.Deg > 0) peer.Degree = wire.Deg;
                RefreshIndirect(linkRoom);
                break;

            case Wire.Presence when wire.Room != null && wire.Pres != null
                                    && ResolveRoom(peer, wire.Room) is { } presRoom && presRoom.MemberStates.ContainsKey(peer.Id):
                OnPresence(peer, presRoom, wire.Pres);
                break;

            case Wire.Typing:
                if (peer.Name == null) break; // the hello comes first
                if (!rate.AdmitTyping()) { Dropped(peer, rate, "sent too many typing beacons"); break; }
                OnTyping(peer, wire);
                break;

            case Wire.ReadReceipt:
                if (peer.Name == null) break;
                if (!rate.AdmitTyping()) { Dropped(peer, rate, "sent too many read receipts"); break; }
                OnReadReceipt(peer, wire);
                break;

            case Wire.Voice when wire.Room != null && wire.Vox != null
                                 && ResolveRoom(peer, wire.Room) is { } voiceRoom && voiceRoom.MemberStates.ContainsKey(peer.Id):
                OnVoiceState(peer, voiceRoom, wire.Vox, ReadPqKeys(wire.PqK));
                break;

            case Wire.VoiceBeat when wire.Room != null && wire.Beats != null
                                     && ResolveRoom(peer, wire.Room) is { } beatRoom && beatRoom.MemberStates.ContainsKey(peer.Id):
                OnVoiceBeats(peer, beatRoom, wire.Beats);
                break;

            case Wire.VoiceHave when wire.Room != null && wire.Have != null
                                     && ResolveRoom(peer, wire.Room) is { } haveRoom && haveRoom.MemberStates.ContainsKey(peer.Id):
                OnVoiceHave(peer, haveRoom, wire.Have);
                break;

            case Wire.VoiceAsk when wire.Room != null && wire.Have != null
                                    && ResolveRoom(peer, wire.Room) is { } askRoom && askRoom.MemberStates.ContainsKey(peer.Id):
                OnVoiceAsk(peer, askRoom, wire.Have);
                break;

            case Wire.Sound when wire.Room != null && wire.Snd != null
                                 && ResolveRoom(peer, wire.Room) is { } soundRoom && soundRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitSoundList()) { Dropped(peer, rate, "sent too many sound lists"); break; }
                OnSounds(peer, soundRoom, wire.Snd, ReadPqKeys(wire.PqK));
                break;

            case Wire.Pin when wire.Room != null && wire.Pn != null
                               && ResolveRoom(peer, wire.Room) is { } pinRoom && pinRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitPinList()) { Dropped(peer, rate, "sent too many pinned-message lists"); break; }
                OnPins(peer, pinRoom, wire.Pn, ReadPqKeys(wire.PqK));
                break;

            case Wire.Gif when wire.Room != null && wire.Gf != null
                               && ResolveRoom(peer, wire.Room) is { } gifRoom && gifRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitGifList()) { Dropped(peer, rate, "sent too many GIF lists"); break; }
                OnGifs(peer, gifRoom, wire.Gf, ReadPqKeys(wire.PqK));
                break;

            case Wire.Playlist when wire.Room != null && wire.Pls != null
                                    && ResolveRoom(peer, wire.Room) is { } listRoom && listRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitPlaylist()) { Dropped(peer, rate, "sent too many playlists"); break; }
                OnPlaylist(peer, listRoom, wire.Pls, ReadPqKeys(wire.PqK));
                break;

            case Wire.PlaylistAsk when wire.Room != null && wire.Ask != null
                                       && ResolveRoom(peer, wire.Room) is { } askRoom && askRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitPlaylist()) { Dropped(peer, rate, "sent too many playlist requests"); break; }
                OnAsk(peer, askRoom, wire);
                break;

            case Wire.PlaylistAnswer when wire.Room != null
                                          && ResolveRoom(peer, wire.Room) is { } answerRoom && answerRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitPlaylist()) { Dropped(peer, rate, "sent too many playlist answers"); break; }
                OnPlaylistAnswer(peer, answerRoom, wire);
                break;

            case Wire.Roles when wire.Room != null && wire.Rol != null
                                 && ResolveRoom(peer, wire.Room) is { } roleRoom && roleRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitRoleList()) { Dropped(peer, rate, "sent too many admin lists"); break; }
                OnRoles(peer, roleRoom, wire.Rol, ReadPqKeys(wire.PqK));
                break;

            case Wire.Moderate when wire.Room != null && wire.Mod != null
                                    && ResolveRoom(peer, wire.Room) is { } modRoom && modRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitModList()) { Dropped(peer, rate, "sent too many bans or deletions"); break; }
                OnMods(peer, modRoom, wire.Mod, ReadPqKeys(wire.PqK));
                break;

            case Wire.Channels when wire.Room != null && wire.Chn != null
                                    && ResolveRoom(peer, wire.Room) is { } chanRoom && chanRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitModList()) { Dropped(peer, rate, "sent too many channel changes"); break; }
                OnChannels(peer, chanRoom, wire.Chn, ReadPqKeys(wire.PqK));
                break;

            // From anyone who proves they hold the secret we hold now, a member or not: a person back from being away is handed the
            // new secret by someone who is not yet a member in our eyes. The owner's signature and the list are what are trusted.
            case Wire.Rekey when wire.Room != null && wire.Rk != null && ResolveRoom(peer, wire.Room) is { } rekeyRoom:
                if (!rate.AdmitModList()) { Dropped(peer, rate, "sent too many key changes"); break; }
                OnRekey(peer, rekeyRoom, wire.Rk, ReadPqKeys(wire.PqK));
                break;

            case Wire.Speed when wire.Spd != null:
                OnSpeed(peer, wire.Spd);
                break;

            case Wire.Link when wire.Lnk != null:
                if (wire.Lnk.Op == "req") OnLink(peer, wire.Lnk); else OnLinkAnswer(peer, wire.Lnk);
                break;

            // One of your other devices joined voice in this room, so you are in voice there and not here.
            case Wire.Takeover when wire.Room != null && IsSibling(peer) && ResolveRoom(peer, wire.Room) is { } takeoverRoom:
                OnVoiceTakeover(peer, takeoverRoom, wire.Ts);
                break;

            case Wire.Play when wire.Room != null && wire.Pl != null
                                && ResolveRoom(peer, wire.Room) is { } playRoom && playRoom.MemberStates.ContainsKey(peer.Id):
                if (!rate.AdmitPlay()) { Dropped(peer, rate, "played too many sounds"); break; }
                OnPlay(peer, playRoom, wire.Pl, ReadPqKeys(wire.PqK));
                break;

            case Wire.Message when wire.Room == null && wire.Text != null && wire.Id != null && wire.Text.Length <= DirectTextMax && wire.Id.Length <= 64:
                if (peer.Name == null) break; // the hello comes first
                // Not acknowledged, so a sender that is simply too fast sends it again later, when there is room.
                if (!rate.AdmitMessages(1)) { Dropped(peer, rate, "sent too many messages"); break; }
                // A message that says who wrote it must be right. One from an older version does not, and stays on this device only.
                if (wire.Sig != null && !VerifyIncomingDirect(peer, wire))
                {
                    _options.Log?.Invoke($"ignored a direct message from {peer.Id.Short}: its signature is not valid");
                    break;
                }
                var directKeys = ReadPqKeys(wire.PqK);
                var incoming = IncomingRecord(peer, wire, wire.Ts);
                // Not acknowledged, like one whose other signature is wrong.
                if (!CheckDirectPq(ref incoming, directKeys, out bool directProven)) break;
                Send(conn, new Wire { Type = Wire.Ack, Have = new[] { wire.Id } });
                if (_seenDirect.Count >= MaxSeenDirect || !_seenDirect.TryAdd(peer.Id.Value + wire.Id, Environment.TickCount64) || IsBlocked(peer.Id))
                {
                    if (directProven) _directHistory.SetVerified(incoming);
                    break;
                }
                _clocks.Observe(peer.Id.Value, wire.Ts, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                long correctedTs = _clocks.Correct(peer.Id.Value, wire.Ts);
                // Kept, and passed to our other devices. One that is already known (it reached another of our devices first) is not shown twice.
                if (!RecordDirect(incoming with { Ts = correctedTs }, mirror: !IsSibling(peer)))
                {
                    if (directProven) _directHistory.SetVerified(incoming);
                    break;
                }
                if (KeepDirectPqKeys(incoming, directKeys)) SavePqKeys();
                var msg = BuildMessage(peer.Info, null, wire.Id, wire.Text, DateTimeOffset.FromUnixTimeMilliseconds(correctedTs)) with { Unverified = incoming.Unverified };
                var chat = ChatForIncoming(peer.AccountId);
                chat.RaiseMessage(msg);
                // Pictures from someone we have no connection to through a room or by our own choice are fetched only from our
                // own devices and contacts that have them; otherwise they wait for a click.
                AutoFetch(msg, trustedOnly: !IsAcquaintance(peer));
                break;

            case Wire.Message when wire.Room != null && wire.Msgs != null
                                   && ResolveRoom(peer, wire.Room) is { } liveRoom && liveRoom.MemberStates.ContainsKey(peer.Id):
                // Dropped messages are not lost for good: a member that missed them asks for them when it next syncs.
                if (!rate.AdmitMessages(wire.Msgs.Length)) { Dropped(peer, rate, "sent too many messages"); break; }
                OnGroupMessage(peer, liveRoom, wire.Msgs, live: true, ReadPqKeys(wire.PqK));
                break;

            case Wire.Message when wire.Room != null:
                _options.Log?.Invoke(ResolveRoom(peer, wire.Room) == null
                    ? $"ignored a message from {peer.Id.Short}: it names a room we do not recognise on this connection"
                    : $"ignored a message from {peer.Id.Short}: they are not a member of that room here");
                break;

            case Wire.Sync when wire.Room != null && wire.Have != null
                                && ResolveRoom(peer, wire.Room) is { } syncRoom && syncRoom.MemberStates.ContainsKey(peer.Id):
                OnSyncRequest(peer, syncRoom, wire.Have.Take(2000).ToArray());
                break;

            case Wire.Back when wire.Room != null && wire.Id != null
                                && ResolveRoom(peer, wire.Room) is { } backRoom && backRoom.MemberStates.ContainsKey(peer.Id):
                OnBackRequest(peer, backRoom, wire.Text ?? "", wire.Ts, wire.Id, wire.N);
                break;

            case Wire.Want when wire.Room != null && wire.Have != null
                                && ResolveRoom(peer, wire.Room) is { } wantRoom && wantRoom.MemberStates.ContainsKey(peer.Id):
                OnWantRequest(peer, wantRoom, wire.Have);
                break;

            case Wire.History when wire.Room != null && wire.Msgs != null && Environment.TickCount64 < peer.HistoryExpectedUntil
                                   && ResolveRoom(peer, wire.Room) is { } histRoom && histRoom.MemberStates.ContainsKey(peer.Id):
                histRoom.HistoryReceivedAt = Environment.TickCount64;
                OnGroupMessage(peer, histRoom, wire.Msgs, live: false, ReadPqKeys(wire.PqK));
                break;

            case Wire.Introduce when wire.Room != null && wire.Peers != null
                                     && ResolveRoom(peer, wire.Room) is { } introRoom && introRoom.MemberStates.ContainsKey(peer.Id):
                foreach (var p in wire.Peers.Take(64))
                {
                    if (!IsValidPeerId(p.Id) || p.Id == Id.Value) continue;
                    var target = new PeerId(p.Id);
                    if (IsBlocked(target)) continue;
                    if (_peers.ContainsKey(target) || peer.Connection.IsRelayed) continue;
                    if (!IPEndPoint.TryParse(p.EndPoint, out var ep)) continue;

                    if (_options.TargetConnections <= 0)
                    {
                        _introducedVia.GetOrAdd(target, _ => new()).TryAdd(peer.Id, 0);
                        var dialed = Network.Connect(ep, target);
                        if (p.Sym == true) GuessPorts(dialed, target);
                        ScheduleRelayFallback(target);
                        continue;
                    }
                    var candidate = AddCandidate(ep, target, peer.Id);
                    candidate.StrictRouter = p.Sym == true;
                    if (WantsMore(introRoom) && CanDial(candidate)) Dial(candidate);
                }
                break;
        }
    }

    private const int DirectTextMax = 16_000, MaxSeenDirect = 20_000;

    // What a peer sends beyond its allowance is dropped; one that keeps on is disconnected.
    private void Dropped(PeerState peer, PeerRate rate, string what)
    {
        bool close = rate.RecordDrop(out int total);
        if (total == 1 || close) _options.Log?.Invoke($"{peer.Id.Short} {what}; dropping what is over the limit");
        if (!close) return;
        // It could reconnect at once and start over, so it is refused for a while (longer each time it floods again soon after). Your own devices are trusted.
        if (_options.Limits.BanFirst > TimeSpan.Zero && !IsMyDevice(peer.Id))
        {
            var banned = _floodBans.Ban(peer.Id, Environment.TickCount64);
            _options.Log?.Invoke($"{peer.Id.Short} kept sending past the limit; closing, and refusing it for {banned.TotalSeconds:0} s");
        }
        else _options.Log?.Invoke($"{peer.Id.Short} kept sending past the limit; closing");
        peer.Connection.Close(notifyPeer: true);
    }

    private readonly FloodBans _floodBans;

    /// <summary>Whether a peer that was disconnected for flooding is still being refused (for tests and the diagnostics).</summary>
    internal bool IsBannedForFlooding(PeerId peer) => _floodBans.IsBanned(peer, Environment.TickCount64, out _);

    // A member of one of our rooms, or someone we sought out ourselves. Anyone else who reaches us is a stranger.
    private bool IsAcquaintance(PeerState peer) =>
        _pinned.ContainsKey(peer.Id.Value) || _pinned.ContainsKey(peer.AccountId.Value) || _rooms.Values.Any(r => r.MemberStates.ContainsKey(peer.Id));

    // Connections get a short time to say hello; one that stays silent is only holding a place.
    private void CloseIfSilent(PeerState state)
    {
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(HelloGrace, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (state.Name == null && _peers.TryGetValue(state.Id, out var current) && ReferenceEquals(current, state))
            {
                _options.Log?.Invoke($"{state.Id.Short} never said hello; closing");
                state.Connection.Close(notifyPeer: false);
            }
        });
    }

    private static readonly TimeSpan HelloGrace = TimeSpan.FromSeconds(20);

    private static bool IsValidPeerId(string id) =>
        id.Length == 64 && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    // With immediate set (a path through a member just failed) there is no waiting: another member may already be known.
    // Going round through a member to someone who closed our connection only gets that one closed as well, and everything the two hand each other
    // on connecting sent again, for as long as we keep at it.
    private readonly ConcurrentDictionary<PeerId, long> _turnedAway = new();

    private bool TurnedUsAway(PeerId peer) => _turnedAway.TryGetValue(peer, out var until) && Environment.TickCount64 < until;

    private void ScheduleRelayFallback(PeerId target, bool immediate = false)
    {
        var pending = immediate ? _relayPendingNow : _relayPending;
        if (!_options.EnableRelaying || IsBlocked(target) || !pending.TryAdd(target, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate) await Task.Delay(_options.RelayFallbackDelay, _cts.Token).ConfigureAwait(false);
                int triesWhileOnServer = 0;
                while (!_cts.IsCancellationRequested && WantsPeerRelay(target) && !IsBackedOff(target.Value, Environment.TickCount64) && !TurnedUsAway(target))
                {
                    // Already connected through the shared server: try a few times to move off it, then leave it be.
                    bool onServer = _peers.ContainsKey(target);
                    if (onServer && ++triesWhileOnServer > 3) break;

                    var relay = RelayCandidates(target).FirstOrDefault();
                    if (relay == null)
                    {
                        // No member to go through; a friend of theirs, listed in their record, may do.
                        await TryListedRelayAsync(target, _cts.Token).ConfigureAwait(false);
                        break;
                    }

                    _options.Log?.Invoke(onServer
                        ? $"moving {target.Short} off the shared relay server, via {relay.RemoteId!.Value.Short}"
                        : $"no direct path to {target.Short}; relaying via {relay.RemoteId!.Value.Short}");
                    var conn = Network.ConnectVia(relay, target);
                    await Task.WhenAny(conn.WhenEstablished, Task.Delay(_options.Network.ConnectTimeout, _cts.Token)).ConfigureAwait(false);
                    await Task.Delay(1000, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _options.Log?.Invoke($"relay fallback for {target.Short} failed: {ex.Message}"); }
            finally { pending.TryRemove(target, out _); }
        });
    }

    private Wire NewMessage(string text, string? room) => new()
    {
        Type = Wire.Message,
        Room = room,
        Id = Guid.NewGuid().ToString("N"),
        Text = text,
        Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    private void Send(PeerConnection conn, Wire wire)
    {
        // Messages carry their post-quantum signatures, and the keys for them, only to those who use them: they are large, and earlier versions drop them.
        if (SignaturesIn(wire).Any(s => s != null))
        {
            // A copy: the same message may be on its way to several peers, who do not all take them.
            wire = wire.Copy();
            if (conn.RemoteId is { } to && _peers.TryGetValue(to, out var peer) && peer.TakesContentPq)
                wire.PqK = PqKeysFor(wire.Type == Wire.Voice ? VoiceSignaturesNeedingKeys(peer, wire) : SignaturesIn(wire)) ?? wire.PqK;   // one passed on keeps the keys it came with
            else
            {
                wire.Msgs = wire.Msgs?.Select(m => m with { Pq = null }).ToArray();
                wire.Dm = wire.Dm?.Select(r => r with { Pq = null }).ToArray();
                wire.Dsg = null;
                wire.Snd = wire.Snd?.Select(s => s with { Pq = null }).ToArray();
                wire.Gf = wire.Gf?.Select(g => g with { Pq = null }).ToArray();
                wire.Pn = wire.Pn?.Select(p => p with { Pq = null }).ToArray();
                wire.Pls = wire.Pls?.Select(p => p with { Pq = null }).ToArray();
                wire.Avs = wire.Avs?.Select(a => a with { Pq = null }).ToArray();
                wire.Pfs = wire.Pfs?.Select(a => a with { Pq = null }).ToArray();
                wire.Rvs = wire.Rvs?.Select(a => a with { Pq = null }).ToArray();
                if (wire.Pl != null) wire.Pl = wire.Pl with { Pq = null };
                if (wire.Ask != null) wire.Ask = wire.Ask with { Pq = null };
                wire.Vox = wire.Vox?.Select(v => v with { Pq = null }).ToArray();
                wire.PqK = null;
            }
        }
        try
        {
            var frame = JsonSerializer.SerializeToUtf8Bytes(wire, WireJson);
            if (frame.Length >= CompressAbove && conn.RemoteId is { } dest && _peers.TryGetValue(dest, out var taker) && taker.TakesCompressed)
                frame = Compressed(frame);
            conn.SendReliable(ChannelIds.Chat, frame);
        }
        catch (InvalidOperationException ex)
        {
            _options.Log?.Invoke($"could not send to {conn.RemoteId?.Short}: {ex.Message}");
        }
    }

    // The post-quantum signatures of the content a message carries (those of room control go with their keys already).
    private static IEnumerable<PqSignature[]?> SignaturesIn(Wire wire)
    {
        foreach (var m in wire.Msgs ?? Array.Empty<StoredMessage>()) yield return m.Pq;
        foreach (var r in wire.Dm ?? Array.Empty<DirectRecord>()) yield return r.Pq;
        foreach (var s in wire.Snd ?? Array.Empty<StoredSound>()) yield return s.Pq;
        foreach (var g in wire.Gf ?? Array.Empty<StoredGif>()) yield return g.Pq;
        foreach (var p in wire.Pn ?? Array.Empty<StoredPin>()) yield return p?.Pq;
        foreach (var p in wire.Pls ?? Array.Empty<StoredPlaylist>()) yield return p.Pq;
        foreach (var a in wire.Avs ?? Array.Empty<StoredAvatar>()) yield return a.Pq;
        foreach (var a in wire.Pfs ?? Array.Empty<StoredProfile>()) yield return a.Pq;
        foreach (var a in wire.Rvs ?? Array.Empty<StoredRevocation>()) yield return a.Pq;
        foreach (var v in wire.Vox ?? Array.Empty<StoredVoice>()) yield return v.Pq;
        yield return wire.Pl?.Pq;
        yield return wire.Ask?.Pq;
        yield return wire.Dsg;
    }

    private bool WantsMore(ChatRoom room)
    {
        int target = _options.TargetConnections;
        if (target <= 0) return true;
        if (People(room.MemberStates.Values) >= target) return false;
        return _options.MaxConnections <= 0 || People(_peers.Values) < _options.MaxConnections;
    }

    /// <summary>
    /// How many people these connections are: a person on three devices is one, and your own other devices are none (they connect for syncing, not to spread the room).
    /// The connection limits are in people, so a person's devices do not use up slots meant for others.
    /// </summary>
    private int People(IEnumerable<PeerState> peers) => peers.Where(p => p.AccountId != AccountId && !IsFriendOnTheSide(p)).Select(p => p.AccountId).Distinct().Count();

    private Candidate AddCandidate(IPEndPoint endPoint, PeerId? id, PeerId? via)
    {
        var candidate = _candidates.GetOrAdd(endPoint.ToString(), _ => new Candidate(endPoint));
        if (id != null) candidate.Id = id;
        if (via != null) candidate.Via = via;
        candidate.Seen = Environment.TickCount64;
        if (_candidates.Count > MaxCandidates)
            foreach (var key in _candidates.OrderBy(kv => kv.Value.Seen).Take(_candidates.Count - MaxCandidates).Select(kv => kv.Key).ToList())
                _candidates.TryRemove(key, out _);
        return candidate;
    }

    // Discovery also returns our own announcement; that does not count as finding anyone.
    private bool IsSomeoneElse(IPEndPoint endPoint)
    {
        if (_peerCache.IsSelf(endPoint)) return false;
        if (endPoint.Port == _mux.LocalPort && IPAddress.IsLoopback(endPoint.Address)) return false;
        var status = NetworkStatus;
        return !endPoint.Equals(status.Nat.PublicEndPoint) && !endPoint.Equals(status.Mapping?.ExternalEndPoint) && !endPoint.Equals(status.Relay);
    }

    private bool IsBackedOff(string key, long now) => _backoff.TryGetValue(key, out var until) && now < until;

    private bool IsConnectedTo(IPEndPoint endPoint) => _peers.Values.Any(p => p.Connection.RemoteEndPoint.Equals(endPoint));

    private bool IsDialable(Candidate c) =>
        (c.LastDial == 0 || Environment.TickCount64 - c.LastDial >= RedialMs) && Environment.TickCount64 >= c.NextDial && CanDial(c);

    private bool CanDial(Candidate c)
    {
        long now = Environment.TickCount64;
        if (c.EndPoint.Port == _mux.LocalPort && IPAddress.IsLoopback(c.EndPoint.Address)) return false;
        if (_peerCache.IsSelf(c.EndPoint)) return false;
        if (IsBackedOff(c.EndPoint.ToString(), now)) return false;
        if (_removedHere || c.Id is { } id && (IsBackedOff(id.Value, now) || _peers.ContainsKey(id) || IsBlocked(id) || IsRevoked(id))) return false;
        if (IsRedundantServerPath(c.EndPoint, c.Id)) return false;
        return !IsConnectedTo(c.EndPoint);
    }

    /// <summary>Takes one dial from the budget; false when too many were made recently.</summary>
    private bool ReserveDial()
    {
        long now = Environment.TickCount64;
        lock (_dialTimes)
        {
            while (_dialTimes.Count > 0 && now - _dialTimes.Peek() > DialWindowMs) _dialTimes.Dequeue();
            if (_dialTimes.Count >= DialBudget) return false;
            _dialTimes.Enqueue(now);
            return true;
        }
    }

    private void Dial(Candidate c)
    {
        if (!ReserveDial()) return;
        c.LastDial = Environment.TickCount64;
        _options.Log?.Invoke($"dialing {c.EndPoint}{(c.Id is { } who ? " (" + who.Short + ")" : "")}{(c.Failures > 0 ? $", attempt {c.Failures + 1}" : "")}");
        if (c.Id is { } id && c.Via is { } via)
        {
            _introducedVia.GetOrAdd(id, _ => new()).TryAdd(via, 0);
            var conn = Network.Connect(c.EndPoint, id);
            if (c.StrictRouter) GuessPorts(conn, id);
            ScheduleRelayFallback(id);
        }
        else Network.Connect(c.EndPoint, c.Id);
    }

    private void TopUpConnections(ChatRoom room)
    {
        if (_options.TargetConnections <= 0) return;
        long now = Environment.TickCount64;
        int pending = _candidates.Values.Count(c => c.LastDial != 0 && now - c.LastDial < RedialMs && !IsConnectedTo(c.EndPoint));
        int need = _options.TargetConnections - People(room.MemberStates.Values) - pending;
        if (_options.MaxConnections > 0) need = Math.Min(need, _options.MaxConnections - People(_peers.Values) - pending);
        if (need <= 0) return;
        // Known members first (best remembered first), then the rest in random order so no one address is favoured.
        var wave = _candidates.Values.Where(IsDialable)
            .OrderByDescending(c => c.Rank).ThenByDescending(c => c.Id != null).ThenBy(_ => Random.Shared.Next())
            .Take(need).ToList();
        for (int i = 0; i < wave.Count; i++)
        {
            if (i < DialImmediately) { Dial(wave[i]); continue; }
            var candidate = wave[i];
            int delay = (i - DialImmediately + 1) * DialStaggerMs;
            // Mark it as pending now so the next top-up does not count it twice, then dial if it is still needed.
            candidate.LastDial = Environment.TickCount64;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, _cts.Token).ConfigureAwait(false);
                    if (WantsMore(room) && CanDial(candidate)) Dial(candidate);
                }
                catch (OperationCanceledException) { }
            });
        }
    }

    private bool IsPinned(PeerState p) =>
        IsFriend(p) || UsesUsForAFriend(p.Id) ||
        _pinned.ContainsKey(p.Id.Value) || _pinned.ContainsKey(p.Connection.RemoteEndPoint.ToString()) || _directChats.ContainsKey(p.Id);

    private bool EnforceCap(PeerState peer)
    {
        int max = _options.MaxConnections;
        // People, not devices, are counted, but a person cannot use any number of devices to get around the limit: there is a ceiling on connections too.
        if (max <= 0 || (People(_peers.Values) <= max && _peers.Values.Count(p => !IsFriendOnTheSide(p)) <= max * 2) || IsPinned(peer)) return true;

        // In a stream's tree, members we have not heard of yet connect to ask where to attach, or to attach to us.
        // They are let in over the limit for a moment; the ones that become our neighbours are pinned and stay.
        // So is someone coming through us to a friend of ours: they stay once we are passing things on for them.
        if ((TakesPartInStream || RelaysForAFriend) && People(_peers.Values) <= max + MediaGraceConnections)
        {
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(MediaGraceMs, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (_peers.TryGetValue(peer.Id, out var current) && ReferenceEquals(current, peer) && People(_peers.Values) > max && !IsPinned(current)) Drop(current);
            });
            return true;
        }

        if (peer.Degree <= MinDegree)
        {
            var victims = _peers.Values
                .Where(p => p.Id != peer.Id && p.Name != null && p.Degree > MinDegree && !IsPinned(p))
                .ToList();
            if (victims.Count > 0)
            {
                Drop(victims[Random.Shared.Next(victims.Count)]);
                return true;
            }
        }
        Drop(peer);
        return false;
    }

    private void Drop(PeerState peer)
    {
        long until = Environment.TickCount64 + BackoffMs;
        _backoff[peer.Id.Value] = until;
        _backoff[peer.Connection.RemoteEndPoint.ToString()] = until;
        _options.Log?.Invoke($"over the connection limit; dropping {peer.Id.Short}");
        peer.Connection.Close(notifyPeer: true);
    }

    private Task MaintainRoomAsync(ChatRoom room)
    {
        long now = Environment.TickCount64;
        PurgeExpired(room, SweepGap);
        TopUpConnections(room);
        MaintainRoster(room);
        MaintainVoice(room, now);
        MaintainSounds(room, now);
        foreach (var member in room.MemberStates.Values) EnsureStandby(member);

        if (now - room.LastPresenceAt >= _options.PresenceInterval.TotalMilliseconds)
        {
            room.LastPresenceAt = now;
            SendPresence(room);
        }
        if (_options.TargetConnections > 0 && now - room.LastShuffleAt >= _options.ShuffleInterval.TotalMilliseconds)
        {
            room.LastShuffleAt = now;
            ShuffleMembers(room);
        }

        long stale = now - (long)(PresenceLifetime.TotalMilliseconds * 2);
        lock (room.IndirectGate)
            foreach (var id in room.Presence.Where(kv => kv.Value.SeenAt < stale).Select(kv => kv.Key).ToList()) room.Presence.Remove(id);
        RefreshIndirect(room);
        return Task.CompletedTask;
    }

    private void ShuffleMembers(ChatRoom room)
    {
        var members = room.MemberStates.Values.Where(m => !m.Connection.IsRelayed).ToList();
        foreach (var member in members)
        {
            var sample = members.Where(o => o.Id != member.Id).OrderBy(_ => Random.Shared.Next()).Take(3).Select(ToWirePeer).ToArray();
            if (sample.Length > 0)
                Send(member.Connection, new Wire { Type = Wire.Introduce, Room = RefTo(room, member), Peers = sample });
        }
    }

    private async Task RunLoopAsync(Func<Task> action, string what, Func<bool>? stop = null, TimeSpan? every = null)
    {
        try
        {
            while (!_cts.IsCancellationRequested && stop?.Invoke() != true)
            {
                try { await action().ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _options.Log?.Invoke($"{what} failed: {ex.Message}");
                }
                await Task.Delay(every ?? _options.DiscoveryInterval, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }
}
