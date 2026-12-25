using System.Collections.Concurrent;
using System.Security.Cryptography;
using Yaparr.Identity;
using Yaparr.Transport;
using Yaparr.Voice;

namespace Yaparr.Chat;

internal sealed class ChildLink
{
    public long HeardAt;
    public int Cap;
    public long LastReplayAt;
    /// <summary>What the viewers under this child last said about the stream, and when (see <see cref="MediaQuality"/>).</summary>
    public MediaQuality Quality;
    public long QualityAt;
}

internal sealed record MapNode(PeerId Parent, int Cap);

/// <summary>One shared stream as this node sees it: what it is, where we sit in its tree, and who we pass it to.</summary>
internal sealed class MediaGroup
{
    public readonly object Gate = new();
    public string Id = "";
    public uint Tag;
    public ChatRoom Room = null!;
    public StoredMedia Ann = null!;
    public MediaGroupInfo Info = null!;
    public byte[] RootPub = Array.Empty<byte>();

    /// <summary>The sharer signs lists of packets (see <see cref="StoredMedia.Lists"/>), and what they have said.</summary>
    public bool Listed => Ann.Lists == true && Info.Signed && !Info.Upstream;
    public readonly PacketLists Lists = new();

    /// <summary>Checks the packets of a signed stream, with <see cref="RootPub"/> read once (made at the first packet).</summary>
    public Yaparr.Identity.PublicKeyCheck RootCheck => _rootCheck ??= new(RootPub);
    private volatile Yaparr.Identity.PublicKeyCheck? _rootCheck;
    public int RootFanout;

    /// <summary>Root only: the number of places was not chosen by the caller, so a connection that can carry more copies than the default uses them (up to <see cref="UploadPlan.MaxFanout"/>).</summary>
    public bool RootGrows;
    public long AnnSeenAt, LastAnnouncedAt;
    /// <summary>We could not reach the root for a while, so for choosing a new one this group is treated as gone.</summary>
    public bool Suspect;

    /// <summary>We take part: packets are handed to <see cref="Deliver"/>, and we send too if the group is two-way.</summary>
    public bool Joined;
    public bool IsRoot;
    public PeerId? Parent;
    public long ParentHeardAt;
    public PeerId? Placed;
    public long PlacedAt, LastRequestAt, AttachDialSince, UnreachableSince;
    /// <summary>When the one in <see cref="Placed"/> was first asked to take us, or 0 if not yet.</summary>
    public long AttachAskedAt;
    /// <summary>When a member we sat under went silent or dropped, or 0 (also 0 if that was the sharer).</summary>
    public long LostAt;
    public readonly HashSet<PeerId> Exclude = new();
    public long ExcludeSince;
    public readonly Dictionary<PeerId, ChildLink> Children = new();
    // What each neighbour may still send of this stream, and who has already been logged for going over.
    public readonly Dictionary<PeerId, MediaAllowance> Allowances = new();
    public readonly HashSet<PeerId> OverLimitLogged = new();
    /// <summary>Root only: who sits under whom, learned from the reports that travel up the tree.</summary>
    public readonly Dictionary<PeerId, MapNode> Map = new();
    /// <summary>Root only: when the map was last checked against the members, and where in it that check has got to.</summary>
    public long AuditAt;
    /// <summary>Root only: who asked to join and when (first, latest), until they are attached. Shows those who keep asking without getting in.</summary>
    public readonly Dictionary<PeerId, (long First, long Last)> JoinAsked = new();
    public int AuditCursor;
    public Action<MediaPacket>? Deliver;

    /// <summary>Called at the root when a viewer needs a new key frame.</summary>
    public Action? KeyRequested;
    public long LastKeyRequestAt;

    /// <summary>The stream is too big for the shared server, and every way we could reach the tree runs through it.</summary>
    public bool ServerBlocked;
    public int ServerRefusals;

    // Packets recently seen, to give again to a child that missed them; and what we are missing ourselves.
    public readonly Dictionary<uint, byte[]> Recent = new();
    public readonly Queue<(uint Seq, long At)> RecentOrder = new();
    public bool SeenAny, NackRunning;
    /// <summary>
    /// How long a packet may be missing before it is asked for. In a picture the packets come close together and may overtake one another. Those of a screen's sound are sent
    /// 20 ms or more apart, so one that is overtaken is as good as lost; it is also noticed that much later and is soon due to be played, so it is asked for at once.
    /// </summary>
    public int AskAfterMs => Ann?.Kind == "screen-audio" ? 0 : 30;
    public uint HighestSeq;
    public readonly Dictionary<uint, long> Missing = new();
    public readonly Dictionary<uint, long> Asked = new();
    public readonly Dictionary<uint, int> AskCount = new();

    // A replay from the parent: which numbers it promised (first to last), which have come, and when the last one did.
    public bool ReplayExpected, ReplayChecking;
    public uint ReplayFirst, ReplayLast, ReplayMax;
    public HashSet<uint> ReplayGot = new();
    public readonly Dictionary<uint, long> ReplayAsked = new();
    public readonly Dictionary<uint, int> ReplayAskCount = new();
    public long LastReplayPacketAt;
    public long Retransmitted, Recovered;
    /// <summary>Packets that were asked for again and not sent because repairs had used the share of the stream they may use (see <see cref="ChatNode.RepairShare"/>).</summary>
    public long RepairsRefused;
    /// <summary>What the stream carries now, in kbit/s, when that is not what it was announced with (a sharer that lowered the bitrate); 0 means the announced one.</summary>
    public int EffectiveKbps;
    public TokenBucket? RepairBucket;
    // What the receiving end saw of the packets, to tell a link that loses them from one that only delivers them late, and a viewer that asks for
    // too much from one that asks for too little: packets that came, gaps noticed when a later one came first, gaps too big to ask about, packets that
    // then arrived by themselves (late) or after being asked for, packets never seen at all, and the requests made.
    public long PacketsSeen, GapsNoticed, BigGaps, ArrivedLate, RepairedAfterAsking, GaveUp, NacksSent, PacketsAsked;

    /// <summary>A viewer: how this device judges its own picture, asked for every two seconds and sent up the tree; null when it does not (a sharer, a relay without a picture).</summary>
    public Func<ViewerQualitySample>? QualityProvider;
    public long QualitySentAt;
    /// <summary>At the root: what the viewers say, folded, and when it was last worked out.</summary>
    public MediaQuality RoomQuality;
    public long RoomQualityAt;
    /// <summary>At the root: whether the sharer's own link is fine, as the sharer measures it (see <see cref="MediaSource.OwnLinkFine"/>), and when the room state was last sent down.</summary>
    public bool OwnLinkFine = true;
    public long RoomSentAt;
    /// <summary>What the root last said about the room (see <see cref="RoomState"/>), as it came from the parent, and when.</summary>
    public RoomState RoomStateIn;
    public long RoomStateAt;

    public uint Seq;
    public readonly Dictionary<ulong, SeqWindow> Windows = new();
    public readonly Dictionary<ulong, PeerId> Origins = new();
    // The packets since the last key, by number, for a viewer that joins late or has to start over.
    public readonly Dictionary<uint, byte[]> Cache = new();
    public int CacheBytes;
    public bool CacheHasKey;
    public uint CacheKeySeq, CacheMaxSeq;

    /// <summary>True when the cache holds every packet from the key to the newest one, with no hole.</summary>
    public bool CacheUsable => CacheHasKey && Cache.Count == (int)(CacheMaxSeq - CacheKeySeq) + 1;
    public long Forwarded, Delivered, Dropped, Duplicates;

    public string Kind => Info.Kind;
    public bool Attached => IsRoot || Parent != null;
}

/// <summary>The sending end of a stream you share with a room. Dispose it to stop sharing.</summary>
public sealed class MediaSource : IDisposable
{
    private readonly ChatNode _node;
    private readonly MediaGroup _group;
    private uint _frameId;
    private Timer? _probe;
    private long _lastSendAt;
    private int _probesLeft;

    internal MediaSource(ChatNode node, MediaGroup group)
    {
        _node = node;
        _group = group;
        group.KeyRequested = () => KeyFrameRequested?.Invoke();
    }

    public MediaGroupInfo Info => _group.Info;

    /// <summary>The most one packet can carry.</summary>
    public int MaxPayload => MediaWire.MaxPayload(_group.Info.Signed);

    /// <summary>Sends one packet to everyone watching. Mark the first packet of each independently decodable section as a key.</summary>
    public void Send(ReadOnlySpan<byte> payload, bool isKey = false) => _node.PublishMedia(_group, payload, isKey);

    /// <summary>
    /// Sends one frame of any size (up to 4 MB): it is cut into packets, spread out over time so a big key frame does not
    /// arrive as one burst, and put back together by <see cref="MediaView.FrameReceived"/>. A key frame is one a viewer can
    /// start from; send one first, and again whenever <see cref="KeyFrameRequested"/> is raised.
    /// </summary>
    public async Task SendFrameAsync(ReadOnlyMemory<byte> frame, bool isKey, CancellationToken ct = default)
    {
        if (frame.Length == 0 || frame.Length > Fragments.MaxFrameBytes) throw new ArgumentException("A frame is between 1 byte and 4 MB.", nameof(frame));
        // A frame of several packets in a stream that signs lists: the packets carry no signature of their own, so each holds that much more.
        bool listed = _group.Listed && Fragments.Count(frame.Length, MaxPayload) > 1;
        int room = listed ? MediaWire.MaxPayload(false) : MaxPayload;
        int count = Fragments.Count(frame.Length, room);
        int per = room - Fragments.HeaderSize;
        uint id = Interlocked.Increment(ref _frameId);
        // Fast enough for a key frame to go out in a fraction of a second, slow enough not to overflow the buffers on the way or to fill a
        // home connection's queue, where a burst makes voice packets wait behind it.
        int copies, kbps;
        // The pace follows what the stream carries now, so that a sharer that lowered its bitrate also slows the burst of each key frame.
        lock (_group.Gate) { copies = _group.Children.Count; kbps = _group.EffectiveKbps > 0 ? _group.EffectiveKbps : _group.Info.Kbps; }
        double rate = UploadPlan.FramePaceBytesPerSecond(_node.MeasuredUploadBytesPerSecond, kbps, copies);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        long sent = 0;
        byte[] Fragment(int i) => Fragments.Pack(id, i, count, isKey, frame.Slice(i * per, Math.Min(per, frame.Length - i * per)).Span);
        // Nobody to send to (nobody is watching): nothing goes on the wire, so there is nothing to space out, and waiting would only hold the frame sender back (each frame
        // took most of the time between two pictures, and any stall then built a backlog that was thrown away). The packets are still made, for the cache a new viewer starts from.
        async ValueTask Pace(int bytes)
        {
            Volatile.Write(ref _lastSendAt, Environment.TickCount64);   // no probe in the middle of a frame
            sent += bytes;
            if (copies == 0) return;
            double ahead = sent * 1000.0 / rate - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (ahead > 2) await Task.Delay((int)ahead, ct).ConfigureAwait(false);
        }
        if (listed)
        {
            for (int from = 0; from < count; from += MediaWire.PerList)
            {
                var payloads = Enumerable.Range(from, Math.Min(MediaWire.PerList, count - from)).Select(Fragment).ToList();
                foreach (var (packet, seq, key) in _node.PackListed(_group, payloads, isKey && from == 0))
                {
                    _node.PublishPacket(_group, packet, seq, key);
                    await Pace(packet.Length).ConfigureAwait(false);
                }
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                var piece = Fragment(i);
                _node.PublishMedia(_group, piece, isKey && i == 0);
                await Pace(piece.Length + MediaWire.HeaderSize).ConfigureAwait(false);
            }
        }
        ArmProbe();
    }

    // Receivers only notice a lost packet when a later one arrives. After the last frame nothing does, so two tiny
    // packets follow a moment later; they carry numbers, and so show what is missing before them.
    private void ArmProbe()
    {
        Volatile.Write(ref _lastSendAt, Environment.TickCount64);
        Volatile.Write(ref _probesLeft, 2);
        (_probe ??= new Timer(_ => Probe(), null, Timeout.Infinite, Timeout.Infinite)).Change(80, Timeout.Infinite);
    }

    private void Probe()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _lastSendAt) < 70) return;
        try { _node.PublishMedia(_group, new byte[] { 0 }, false); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return; }
        if (Interlocked.Decrement(ref _probesLeft) > 0) _probe?.Change(80, Timeout.Infinite);
    }

    /// <summary>A viewer lost something it cannot do without; send a key frame soon. Raised at most once a second.</summary>
    public event Action? KeyFrameRequested;

    public MediaStatus Status => _node.StatusOf(_group);

    /// <summary>
    /// What the stream carries now in kbit/s, when the sharer has lowered or raised it from what was announced: repairs may use a quarter of it (see
    /// <see cref="ChatNode.RepairShare"/>). Set it whenever the encoder is given a new bitrate.
    /// </summary>
    public int EffectiveKbps
    {
        get { lock (_group.Gate) return _group.EffectiveKbps > 0 ? _group.EffectiveKbps : _group.Info.Kbps; }
        set => _node.SetEffectiveKbps(_group, value);
    }

    /// <summary>
    /// What the viewers say about how the stream is going, folded: how many reported, how many are in trouble (see <see cref="MediaQuality"/>). Only viewers that
    /// reported are in it (an older version does not), and only what is under ten seconds old; none at all is <see cref="MediaQuality.None"/>, which means no information.
    /// </summary>
    public MediaQuality Room => _node.RoomQualityOf(_group);

    /// <summary>
    /// Whether the sharer's own link is fine (it had no trouble sending), as the sharer measures it. Said to the viewers with the state of the room, so that one that is the
    /// only one in trouble can be told so only when the cause is not the sharer's own link. True until set.
    /// </summary>
    public bool OwnLinkFine
    {
        get { lock (_group.Gate) return _group.OwnLinkFine; }
        set { lock (_group.Gate) _group.OwnLinkFine = value; }
    }

    /// <summary>Everyone who is watching now, however far down the tree they sit, as far as the reports up the tree have said.</summary>
    public IReadOnlyList<PeerId> Viewers => _node.ViewersOf(_group);

    /// <summary>Whether <see cref="Viewers"/> has anyone in it, without making the list (asked for every picture).</summary>
    public bool HasViewers { get { lock (_group.Gate) return _group.Children.Count > 0 || _group.Map.Count > 0; } }

    /// <summary>What everyone watching this stream, or asking to, can play (see <see cref="VideoFormats"/>); all of it when nobody is.</summary>
    public VideoFormats ViewersDecode => _node.ViewersDecode(_group);

    /// <summary>
    /// People who keep asking to join but are not getting in, for at least <paramref name="after"/> (the stream cannot reach them or
    /// they cannot reach any place in the tree).
    /// </summary>
    public IReadOnlyList<PeerId> Unreached(TimeSpan after) => _node.UnreachedViewers(_group, after);

    public void Dispose()
    {
        _probe?.Dispose();
        _node.StopMedia(_group);
    }
}

/// <summary>Where a viewer gets whole frames from: a stream someone shares with the room, or the sharer's own encoder (for a preview).</summary>
public interface IMediaFrameSource
{
    event Action<MediaFrame>? FrameReceived;

    /// <summary>The watcher cannot go on from what it has (it fell behind, say) and needs a key frame. Nothing where the source cannot make one.</summary>
    void AskForKey() { }
}

/// <summary>Watching a stream someone shares with the room. Dispose it to stop.</summary>
public sealed class MediaView : IDisposable, IMediaFrameSource
{
    /// <summary>Asks for a key frame: of whoever above us has one, or of the sharer. At most once a second, however often it is called.</summary>
    public void AskForKey() => _node.RequestKeyFrame(_group);

    private readonly ChatNode _node;
    private readonly MediaGroup _group;
    private readonly object _gate = new();
    private FrameAssembler? _assembler;
    private Timer? _timer;
    private Action<MediaFrame>? _frame;

    internal MediaView(ChatNode node, MediaGroup group)
    {
        _node = node;
        _group = group;
        lock (group.Gate) { group.Joined = true; group.Deliver = OnPacket; }
    }

    public MediaGroupInfo Info => _group.Info;

    /// <summary>
    /// How this viewer judges its own picture; asked for every two seconds, and sent up the tree with what the viewers below report, so that the sharer
    /// can tell a room that struggles from one viewer that does (see <see cref="ViewerQualityMeter"/>). Leave it unset to say nothing.
    /// </summary>
    public Func<ViewerQualitySample>? QualityProvider
    {
        get { lock (_group.Gate) return _group.QualityProvider; }
        set { lock (_group.Gate) _group.QualityProvider = value; }
    }

    /// <summary>
    /// What the root last said about the room (how many viewers reported, how many are in trouble, whether the sharer's own link is fine), or null when nothing came
    /// in the last fifteen seconds (an older sharer or relay does not send it). It is what lets a viewer be told that it is the only one in trouble (see <see cref="LoneStrugglerWatch"/>).
    /// </summary>
    public RoomState? RoomState => _node.RoomStateOf(_group);

    /// <summary>A packet arrived. It can come from any thread.</summary>
    public event Action<MediaPacket>? Received;

    /// <summary>
    /// A whole frame arrived (for streams sent with <see cref="MediaSource.SendFrameAsync"/>), in order and without gaps.
    /// After a loss nothing is delivered until the next key frame, which this asks the sharer for.
    /// </summary>
    public event Action<MediaFrame>? FrameReceived
    {
        add { lock (_gate) { _frame += value; _assembler ??= StartFraming(); } }
        remove { lock (_gate) _frame -= value; }
    }

    public long FramesDelivered { get { lock (_gate) return _assembler?.Delivered ?? 0; } }
    public long FramesLost { get { lock (_gate) return _assembler?.Lost ?? 0; } }
    /// <summary>Frames the sender made that were never shown (lost, or thrown away while waiting for a key frame).</summary>
    public long FramesMissed { get { lock (_gate) return _assembler?.Missed ?? 0; } }

    public MediaStatus Status => _node.StatusOf(_group);

    private FrameAssembler StartFraming()
    {
        _timer = new Timer(_ => Feed(null), null, 100, 100);
        return new FrameAssembler(reorderWaitMs: 400, Environment.TickCount64);
    }

    private void OnPacket(MediaPacket packet)
    {
        Received?.Invoke(packet);
        Feed(packet);
    }

    private void Feed(MediaPacket? packet)
    {
        bool ask;
        lock (_gate)
        {
            if (_assembler == null) return;
            var ready = new List<MediaFrame>();
            long now = Environment.TickCount64;
            ask = packet != null ? _assembler.Add(packet.Origin, packet.Payload.Span, now, ready) : _assembler.Tick(now, ready);
            foreach (var frame in ready)
            {
                try { _frame?.Invoke(frame); }
                catch (Exception) { }
            }
        }
        if (ask) _node.RequestKeyFrame(_group);
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _node.LeaveMedia(_group);
    }
}

// Streams that many people take part in, such as a shared screen or a large voice channel, cannot be sent to each
// person from one machine. They are passed along a tree instead: the sharer (the root) sends to a few members, and
// each of those passes it on to a few more. The root decides where each newcomer attaches, which keeps the tree
// loop-free and shallow, and members who lose their parent just ask the root again.
public sealed partial class ChatNode
{
    private const int MaxMediaGroupsPerRoom = 16;
    private const int MaxReach = 32;
    private const long PlaceValidMs = 10_000, RequestGapMs = 300, ExcludeMs = 30_000, DialGiveUpMs = 8_000, ServerBlockedRetryMs = 10_000;
    private const int MaxCacheBytes = 512 * 1024, MediaGraceConnections = 24;
    private const int MediaGraceMs = 8_000;

    private bool TakesPartInStream => _rooms.Values.Any(r => r.Media.Values.Any(g => g.Joined || g.IsRoot));

    private readonly ConcurrentDictionary<uint, MediaGroup> _mediaByTag = new();
    private readonly ConcurrentDictionary<PeerId, long> _mediaDials = new();
    private TokenBucket? _mediaBudget;

    private int _mediaBudgetRate;

    // What this device passes on for others: the configured amount, or what its measured upload allows.
    private TokenBucket MediaBudget
    {
        get
        {
            int rate = ForwardBytesPerSecond;
            var budget = _mediaBudget;
            if (budget == null || _mediaBudgetRate != rate)
            {
                budget = new TokenBucket(rate, rate);   // holds a second's worth and refills at the rate
                _mediaBudget = budget;
                _mediaBudgetRate = rate;
            }
            return budget;
        }
    }

    // How long the root can stay out of reach, for a member that wants in, before the group is treated as gone.
    private long UnreachableMs => (long)(_options.MediaEdgeTimeout.TotalMilliseconds * 1.5);

    private TimeSpan AnnounceIntervalOf(MediaGroup g) => g.Kind == "voice" ? _options.VoiceAnnounceInterval : _options.MediaAnnounceInterval;

    // A stream not heard from for three announcements is gone.
    private long LifetimeMs(MediaGroup g) => (long)(AnnounceIntervalOf(g).TotalMilliseconds * 3);

    // ---- public API -------------------------------------------------------------------------

    /// <summary>
    /// Starts sharing a stream with a room and returns the end you send into. Everyone in the room is told, and those
    /// who choose to watch (<see cref="WatchMedia"/>) receive what you send, through the tree.
    /// </summary>
    /// <param name="signed">You sign every packet, so members passing it on cannot alter it. Only you send.</param>
    /// <param name="upstream">Everyone in the group can send, not only you.</param>
    /// <param name="kbps">The bitrate the stream needs, in kilobits per second. Streams above <see cref="ChatNodeOptions.MaxMeteredStreamKbps"/> are not carried over the shared relay server.</param>
    public MediaSource StartMedia(ChatRoom room, string kind, string name, bool signed = true, bool upstream = false, int? fanout = null, int kbps = 1000, string? channel = null)
    {
        if (!_rooms.ContainsKey(room.Key)) throw new InvalidOperationException("You are not in that room.");
        if (string.IsNullOrWhiteSpace(kind) || kind.Length > 16 || kind == "voice") throw new ArgumentException("Choose another kind of stream.", nameof(kind));
        var group = CreateRootGroup(room, kind, name, signed, upstream, fanout ?? _options.MediaRootFanout, kbps, channel);
        group.RootGrows = fanout == null;
        return new MediaSource(this, group);
    }

    /// <summary>Starts receiving a stream someone shared (see <see cref="ChatRoom.MediaGroups"/>).</summary>
    public MediaView WatchMedia(ChatRoom room, string groupId)
    {
        if (!room.Media.TryGetValue(groupId, out var g) || g.Kind == "voice") throw new InvalidOperationException("That stream is not shared any more.");
        if (g.IsRoot) throw new InvalidOperationException("You are sharing that stream yourself.");
        var view = new MediaView(this, g);
        AdvanceMedia(g);
        return view;
    }

    public MediaStatus? GetMediaStatus(ChatRoom room, string groupId) => room.Media.TryGetValue(groupId, out var g) ? StatusOf(g) : null;

    internal IReadOnlyList<PeerId> ViewersOf(MediaGroup g)
    {
        lock (g.Gate) return g.Map.Keys.Concat(g.Children.Keys).Distinct().OrderBy(k => k.Value, StringComparer.Ordinal).ToList();
    }

    // Someone who asked a few times over the last while and is neither in the picture of the tree nor a direct child.
    internal IReadOnlyList<PeerId> UnreachedViewers(MediaGroup g, TimeSpan after)
    {
        long now = Environment.TickCount64;
        lock (g.Gate)
        {
            foreach (var gone in g.JoinAsked.Where(kv => now - kv.Value.Last > 30_000).Select(kv => kv.Key).ToList()) g.JoinAsked.Remove(gone);
            return g.JoinAsked.Where(kv => now - kv.Value.First >= after.TotalMilliseconds && !g.Map.ContainsKey(kv.Key) && !g.Children.ContainsKey(kv.Key))
                .Select(kv => kv.Key).OrderBy(k => k.Value, StringComparer.Ordinal).ToList();
        }
    }

    internal MediaStatus StatusOf(MediaGroup g)
    {
        lock (g.Gate)
            return new MediaStatus(g.Id, g.IsRoot, g.Parent, g.Children.Keys.ToList(), g.Delivered, g.Forwarded, g.Dropped, g.Duplicates, g.Retransmitted, g.Recovered, g.ServerBlocked,
                g.PacketsSeen, g.GapsNoticed, g.BigGaps, g.ArrivedLate, g.RepairedAfterAsking, g.NacksSent, g.PacketsAsked, g.GaveUp, g.RepairsRefused);
    }

    // ---- starting, announcing, ending -------------------------------------------------------

    private MediaGroup CreateRootGroup(ChatRoom room, string kind, string name, bool signed, bool upstream, int fanout, int kbps, string? channel = null)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var ann = SignedMedia.Create(_identity, room.Key, kind, id, name, NextTimestamp(), active: true, Math.Clamp(fanout, 1, 64), signed, upstream, Math.Clamp(kbps, 0, 100_000), channel, lists: ListedStreams);
        var g = AddMediaGroup(room, ann) ?? throw new InvalidOperationException("Could not start the stream; try again.");
        lock (g.Gate) { g.IsRoot = true; g.Joined = upstream; }
        SendMediaAnnounce(room, g, active: true);
        room.RaiseMediaChanged();
        return g;
    }

    private MediaGroup? AddMediaGroup(ChatRoom room, StoredMedia ann)
    {
        if (room.Media.Count >= MaxMediaGroupsPerRoom && !room.Media.ContainsKey(ann.Group)) return null;
        var g = new MediaGroup
        {
            Id = ann.Group,
            Tag = MediaWire.TagOf(ann.Group),
            Room = room,
            Ann = ann,
            RootPub = Convert.FromBase64String(ann.Pub),
            RootFanout = ann.Fanout,
            Info = new MediaGroupInfo(ann.Group, ann.Kind, ann.Name, new PeerId(ann.From), ann.Signed, ann.Upstream, ann.Kbps, ann.Chan),
            AnnSeenAt = Environment.TickCount64,
        };
        if (!_mediaByTag.TryAdd(g.Tag, g)) return null;
        if (!room.Media.TryAdd(g.Id, g)) { _mediaByTag.TryRemove(g.Tag, out _); return null; }
        return g;
    }

    private void SendMediaAnnounce(ChatRoom room, MediaGroup g, bool active)
    {
        var ann = SignedMedia.Create(_identity, room.Key, g.Info.Kind, g.Id, g.Info.Name, NextTimestamp(), active, g.RootFanout, g.Info.Signed, g.Info.Upstream, g.Info.Kbps, g.Info.Channel, lists: g.Listed);
        lock (g.Gate) { g.Ann = ann; g.LastAnnouncedAt = g.AnnSeenAt = Environment.TickCount64; }
        foreach (var member in room.MemberStates.Values)
            Send(member.Connection, new Wire { Type = Wire.Media, Room = RefTo(room, member), Ann = new[] { ann } });
    }

    private void SendMediaAnnouncesTo(ChatRoom room, PeerState peer)
    {
        var anns = room.Media.Values.Where(g => g.Ann.Active && (g.IsRoot || Environment.TickCount64 - g.AnnSeenAt <= LifetimeMs(g))).Select(g => g.Ann).Take(8).ToArray();
        if (anns.Length > 0) Send(peer.Connection, new Wire { Type = Wire.Media, Room = RefTo(room, peer), Ann = anns });
    }

    private void OnMediaAnnounce(PeerState peer, ChatRoom room, StoredMedia[] anns)
    {
        bool changed = false;
        foreach (var a in anns.Take(8))
        {
            if (!IsValidPeerId(a.From) || a.From == Id.Value || !SignedMedia.Verify(a, room.Key) || IsBlocked(new PeerId(a.From)) || IsBannedIn(room, new PeerId(a.From))) continue;
            if (room.Media.TryGetValue(a.Group, out var g))
            {
                if (g.Ann.From != a.From || g.Ann.Ts >= a.Ts) continue;
                if (!a.Active)
                {
                    RemoveMediaGroup(g);
                    changed = true;
                    Relay(peer, room, a.From, reference => new Wire { Type = Wire.Media, Room = reference, Ann = new[] { a } });
                    continue;
                }
                lock (g.Gate) { g.Ann = a; g.AnnSeenAt = Environment.TickCount64; g.Suspect = false; }
            }
            else
            {
                if (!a.Active) continue;
                g = AddMediaGroup(room, a);
                if (g == null) continue;
                changed = true;
            }
            Relay(peer, room, a.From, reference => new Wire { Type = Wire.Media, Room = reference, Ann = new[] { a } });
            if (g.Joined) AdvanceMedia(g);
        }
        if (changed) room.RaiseMediaChanged();
    }

    internal void StopMedia(MediaGroup g)
    {
        if (!g.IsRoot) return;
        SendMediaAnnounce(g.Room, g, active: false);
        RemoveMediaGroup(g);
        g.Room.RaiseMediaChanged();
    }

    internal void LeaveMedia(MediaGroup g)
    {
        List<PeerId> neighbours;
        lock (g.Gate)
        {
            if (g.IsRoot) return;
            neighbours = Neighbours(g);
            g.Joined = false;
            g.Deliver = null;
            g.Parent = null;
            g.Placed = null;
            g.Children.Clear();
        }
        foreach (var id in neighbours) SendMedia(id, g, new WireMedia { Op = "leave" });
    }

    // Drops everything we hold about the group, telling the neighbours so they find another way.
    private void RemoveMediaGroup(MediaGroup g)
    {
        List<PeerId> neighbours;
        lock (g.Gate)
        {
            neighbours = Neighbours(g);
            g.Joined = false;
            g.Deliver = null;
            g.Parent = null;
            g.Children.Clear();
            g.Map.Clear();
        }
        foreach (var id in neighbours) SendMedia(id, g, new WireMedia { Op = "leave" });
        _mediaByTag.TryRemove(g.Tag, out _);
        g.Room.Media.TryRemove(g.Id, out _);
    }

    // We no longer pass streams on: those under us in other people's trees are told to look elsewhere. What we share ourselves is not touched.
    private void DropStreamChildren()
    {
        foreach (var g in _rooms.Values.SelectMany(r => r.Media.Values).Where(g => !g.IsRoot))
        {
            List<PeerId> children;
            lock (g.Gate)
            {
                children = g.Children.Keys.ToList();
                g.Children.Clear();
            }
            foreach (var child in children)
            {
                SendMedia(child, g, new WireMedia { Op = "leave" });
                ReportLink(g, child, add: false, 0);
            }
        }
    }

    private List<PeerId> Neighbours(MediaGroup g)
    {
        var all = g.Children.Keys.ToList();
        if (g.Parent is { } p) all.Add(p);
        return all;
    }

    // ---- joining the tree -------------------------------------------------------------------

    private bool TryPeer(PeerId id, out PeerState state)
    {
        if (_peers.TryGetValue(id, out var s) && s.Connection.State == ConnectionState.Established) { state = s; return true; }
        state = null!;
        return false;
    }

    private void SendMedia(PeerId to, MediaGroup g, WireMedia body)
    {
        if (!TryPeer(to, out var state)) return;
        body.Group = g.Id;
        Send(state.Connection, new Wire { Type = Wire.Media, Room = RefTo(g.Room, state), Mx = body });
    }

    // Connects to a member we need as a neighbour, if we are not yet. Dialling can take a while, so this only starts it.
    private void EnsureConnected(PeerId id)
    {
        if (IsConnected(id) || IsBlocked(id) || !_mediaDials.TryAdd(id, Environment.TickCount64)) return;
        _ = Task.Run(async () =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            cts.CancelAfter(20_000);
            try { await OpenDirectChatAsync(id, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            finally { _mediaDials.TryRemove(id, out _); }
        });
    }

    private bool TooBigForServer(MediaGroup g, PeerConnection conn) =>
        g.Info.Kbps > _options.MaxMeteredStreamKbps && IsOnSharedServer(conn);

    // The sharer sends its stream to each member directly under it, so how many places it has depends on its upload just as it does for
    // everyone else: fewer than it was started with when its connection cannot carry that many copies, and more (up to six) when the number
    // was left to the default and its connection can carry them, so that in a small room nobody has to watch through a friend's weaker line.
    // Until the upload is measured nothing changes.
    private int FanoutOf(MediaGroup g) => g.IsRoot
        ? UploadPlan.RootFanout(MeasuredUploadBytesPerSecond, g.Info.Kbps, g.RootFanout, g.RootGrows)
        : IsRelayCapable ? UploadPlan.Fanout(MeasuredUploadBytesPerSecond, g.Info.Kbps, _options.MediaFanout) : 0;

    // Gets us attached if we want to be: asks the root where to go, or goes where it said.
    private void AdvanceMedia(MediaGroup g)
    {
        if (g.IsRoot) return;
        long now = Environment.TickCount64;
        PeerId? placed;
        List<string> exclude;
        lock (g.Gate)
        {
            if (!g.Joined || g.Parent != null) return;
            if (g.Exclude.Count > 0 && now - g.ExcludeSince > ExcludeMs) g.Exclude.Clear();
            // Having found that only the shared server would carry it, ask again only now and then.
            if (now - g.LastRequestAt < (g.ServerBlocked ? ServerBlockedRetryMs : RequestGapMs)) return;
            g.LastRequestAt = now;
            if (g.Placed != null && now - g.PlacedAt > PlaceValidMs) g.Placed = null;
            // Someone who has left a request to attach unanswered this long is not there, whatever the sharer still thinks.
            if (g.Placed is { } silent && g.AttachAskedAt != 0 && now - g.AttachAskedAt > (long)_options.MediaEdgeTimeout.TotalMilliseconds)
            {
                g.Exclude.Add(silent);
                g.ExcludeSince = now;
                g.Placed = null;
            }
            placed = g.Placed;
            exclude = g.Exclude.Select(x => x.Value).ToList();
        }

        if (placed is { } parent)
        {
            if (!TryPeer(parent, out var parentState))
            {
                EnsureConnected(parent);
                lock (g.Gate)
                {
                    if (g.AttachDialSince == 0) g.AttachDialSince = now;
                    else if (now - g.AttachDialSince > DialGiveUpMs) { g.Exclude.Add(parent); g.ExcludeSince = now; g.Placed = null; g.AttachDialSince = 0; }
                }
                return;
            }
            lock (g.Gate) g.AttachDialSince = 0;
            // A stream too big for the shared server is not carried over it: look for a parent we reach another way.
            if (TooBigForServer(g, parentState.Connection))
            {
                lock (g.Gate)
                {
                    g.Exclude.Add(parent);
                    g.ExcludeSince = now;
                    g.Placed = null;
                    if (++g.ServerRefusals >= 2) g.ServerBlocked = true;
                }
                return;
            }
            lock (g.Gate) if (g.AttachAskedAt == 0) g.AttachAskedAt = now;
            SendMedia(parent, g, new WireMedia { Op = "attach", Cap = FanoutOf(g) });
            return;
        }

        if (!TryPeer(g.Info.Root, out _))
        {
            EnsureConnected(g.Info.Root);
            lock (g.Gate)
            {
                if (g.UnreachableSince == 0) g.UnreachableSince = now;
                else if (now - g.UnreachableSince > UnreachableMs) g.Suspect = true;
            }
            return;
        }
        lock (g.Gate) g.UnreachableSince = 0;
        // Only those we reach directly: through a member, a stream gets no more than that member relays, which is far less than a picture needs.
        var reach = g.Room.MemberStates.Keys.Where(id => id != g.Info.Root && TryPeer(id, out var s) && !s.Connection.IsRelayed).Take(MaxReach).Select(id => id.Value).ToArray();
        SendMedia(g.Info.Root, g, new WireMedia { Op = "join", Cap = FanoutOf(g), Exclude = exclude.ToArray(), Reach = reach });
    }

    private void OnMediaControl(PeerState peer, ChatRoom room, WireMedia m)
    {
        if (!room.Media.TryGetValue(m.Group, out var g) || IsBlocked(peer.Id)) return;
        switch (m.Op)
        {
            case "join": OnMediaJoin(peer, g, m); break;
            case "place": OnMediaPlace(peer, g, m); break;
            case "attach": OnMediaAttach(peer, g, m); break;
            case "ok": OnMediaOk(peer, g); break;
            case "refuse": OnMediaRefuse(peer, g); break;
            case "leave": OnMediaLeave(peer, g); break;
            case "ping": OnMediaPing(peer, g); break;
            case "link": OnMediaLink(peer, g, m); break;
            case "audit": OnMediaAudit(peer, g); break;
            case "here": OnMediaHere(peer, g, m); break;
            case "key": OnMediaKey(peer, g); break;
            case "nack": OnMediaNack(peer, g, m); break;
            case "replay": OnMediaReplay(peer, g, m); break;
            case "quality": OnMediaQuality(peer, g, m); break;
            case "room": OnMediaRoom(peer, g, m); break;
        }
    }

    // ---- what the viewers say about the stream -------------------------------------------------------------------

    // Sent every two seconds (the loop that sends them runs every two, so the guard is a little under, or one in two would be skipped and the gap would be four),
    // and good for ten: over a link that loses a good part of what it carries a report can be late by a few seconds, and a figure that went stale in the middle of
    // trouble made the room look silent.
    private const long QualityEveryMs = 2_000, QualitySendGapMs = 1_500, QualityFreshMs = 10_000;
    private const int MaxViewersInReport = 100_000;

    // A child tells what its viewers think of the stream. Kept as sent, a figure per child, so that each report replaces the last; a child that
    // is not ours, or a report that does not add up, is ignored.
    private void OnMediaQuality(PeerState peer, MediaGroup g, WireMedia m)
    {
        if (m.Viewers is < 1 or > MaxViewersInReport || m.Troubled < 0 || m.Troubled > m.Viewers || m.Lossy < 0 || m.Lossy > m.Viewers || m.WorstTenths is < 0 or > 10_000) return;
        lock (g.Gate)
        {
            if (!g.Children.TryGetValue(peer.Id, out var child)) return;
            child.Quality = new MediaQuality(m.Viewers, m.Troubled, m.WorstTenths / 10.0, m.Lossy);
            child.QualityAt = Environment.TickCount64;
        }
    }

    // This device's own judgement (if it is a viewer) and what its children last said that is still fresh, folded into one.
    private MediaQuality FoldQuality(MediaGroup g, long now, bool includeOwn)
    {
        var total = MediaQuality.None;
        Func<ViewerQualitySample>? provider;
        lock (g.Gate)
        {
            provider = includeOwn ? g.QualityProvider : null;
            foreach (var child in g.Children.Values)
                if (child.QualityAt != 0 && now - child.QualityAt <= QualityFreshMs) total = total.Plus(child.Quality);
        }
        if (provider != null)
        {
            try { total = total.Plus(provider().AsQuality); }
            catch (Exception) { }
        }
        return total;
    }

    // Every two seconds: a viewer or a relay sends one report up, the root works out what the room says.
    private void MaintainQuality(MediaGroup g, long now)
    {
        PeerId? parent;
        bool root;
        lock (g.Gate)
        {
            if (!g.IsRoot && !g.Joined) return;
            if (now - g.QualitySentAt < QualitySendGapMs) return;
            g.QualitySentAt = now;
            parent = g.Parent;
            root = g.IsRoot;
        }
        if (root)
        {
            var room = FoldQuality(g, now, includeOwn: false);
            bool send;
            bool fine;
            lock (g.Gate)
            {
                g.RoomQuality = room; g.RoomQualityAt = now;
                send = room.Viewers > 0 && now - g.RoomSentAt >= RoomEveryMs - QualityEveryMs / 2;
                if (send) g.RoomSentAt = now;
                fine = g.OwnLinkFine;
            }
            if (send) PassRoomDown(g, new WireMedia { Op = "room", Viewers = room.Viewers, Troubled = room.Troubled, Fine = fine });
            return;
        }
        var folded = FoldQuality(g, now, includeOwn: true);
        if (folded.Viewers < 1 || parent is not { } up) return;
        SendMedia(up, g, new WireMedia { Op = "quality", Viewers = folded.Viewers, Troubled = folded.Troubled, WorstTenths = (int)Math.Round(folded.WorstFps * 10), Lossy = folded.Lossy });
    }

    // ---- what the root says about the room, down the tree -------------------------------------------------------

    // The root says it every five seconds (the loop that sends it runs every two, so the guard is a little under); a state is good for fifteen.
    private const long RoomEveryMs = 5_000, RoomFreshMs = 15_000;

    // A parent tells how the room is doing. Kept as it came, and passed on to the children (only from the parent we have: a message from anyone else is ignored, which
    // also means it cannot go round in a circle). An old version has no such operation and ignores it, and so does not pass it on.
    private void OnMediaRoom(PeerState peer, MediaGroup g, WireMedia m)
    {
        if (m.Viewers is < 1 or > MaxViewersInReport || m.Troubled < 0 || m.Troubled > m.Viewers) return;
        lock (g.Gate)
        {
            if (g.IsRoot || g.Parent != peer.Id) return;
            g.RoomStateIn = new RoomState(m.Viewers, m.Troubled, m.Fine);
            g.RoomStateAt = Environment.TickCount64;
        }
        PassRoomDown(g, new WireMedia { Op = "room", Viewers = m.Viewers, Troubled = m.Troubled, Fine = m.Fine });
    }

    private void PassRoomDown(MediaGroup g, WireMedia body)
    {
        List<PeerId> children;
        lock (g.Gate) children = g.Children.Keys.ToList();
        foreach (var child in children) SendMedia(child, g, new WireMedia { Op = body.Op, Viewers = body.Viewers, Troubled = body.Troubled, Fine = body.Fine });
    }

    internal RoomState? RoomStateOf(MediaGroup g)
    {
        lock (g.Gate) return g.RoomStateAt != 0 && Environment.TickCount64 - g.RoomStateAt <= RoomFreshMs ? g.RoomStateIn : null;
    }

    internal MediaQuality RoomQualityOf(MediaGroup g)
    {
        lock (g.Gate) return Environment.TickCount64 - g.RoomQualityAt <= QualityFreshMs + QualityEveryMs ? g.RoomQuality : MediaQuality.None;
    }

    // A viewer needs a place to start from. The cache of whoever is closest may have one; if not, the sharer has to make one.
    internal void RequestKeyFrame(MediaGroup g)
    {
        PeerId? up;
        bool root;
        lock (g.Gate)
        {
            long now = Environment.TickCount64;
            if (now - g.LastKeyRequestAt < 1000) return;
            g.LastKeyRequestAt = now;
            up = g.Parent;
            root = g.IsRoot;
        }
        if (root) g.KeyRequested?.Invoke();
        else if (up is { } parent) SendMedia(parent, g, new WireMedia { Op = "key" });
    }

    private void OnMediaKey(PeerState peer, MediaGroup g)
    {
        bool known, hasCache, replay = false;
        lock (g.Gate)
        {
            known = g.Children.TryGetValue(peer.Id, out var child);
            hasCache = g.CacheUsable;
            long now = Environment.TickCount64;
            if (known && hasCache && now - child!.LastReplayAt > 1500) { child.LastReplayAt = now; replay = true; }
        }
        if (!known) return;
        if (replay) ReplayCache(g, peer);
        // A copy was given a moment ago and is still arriving. Only when ours has holes, or is gone, the request goes up
        // to someone whose copy is whole, and in the end to the sharer.
        else if (!hasCache) RequestKeyFrame(g);
    }

    // A child is missing packets we may still have. For a replay (Add set) they are marked so the child takes them even
    // if it saw the numbers before.
    private void OnMediaNack(PeerState peer, MediaGroup g, WireMedia m)
    {
        if (m.Seqs == null) return;
        var found = new List<byte[]>();
        lock (g.Gate)
        {
            if (!g.Children.ContainsKey(peer.Id)) return;
            foreach (var seq in m.Seqs.Take(32))
            {
                if (g.Recent.TryGetValue(seq, out var packet) || g.Cache.TryGetValue(seq, out packet))
                {
                    if (m.Add) { packet = (byte[])packet.Clone(); packet[0] |= MediaWire.ReplayFlag; }
                    found.Add(packet);
                }
            }
        }
        if (found.Count == 0) return;
        // A few at once, the rest spread out at the pace of the stream itself: thirty packets in a row into a path that has just lost some
        // are likely to be lost in the same way.
        _ = ResendPaced(peer, g, found, ResendFirstAtOnce, Math.Max(256_000, g.Info.Kbps * 125.0));
    }

    internal const int ResendFirstAtOnce = 4;

    /// <summary>
    /// What repairs may use, as a share of the stream: a quarter. Repairs used to be paced at the stream's own rate, so a sender facing loss could double what it put
    /// on a link that was already full, which made more loss and more repairs (a viewer on a link that carried about 6 Mbit/s took a 6 Mbit/s share to half its packets
    /// lost, with the repairs on top). What is not repaired in time is lost and costs a key frame; what is repaired at the cost of the stream is lost too.
    /// </summary>
    internal const double RepairShare = 0.25;

    // The most repairs for a group in bytes per second, from the stream it carries (a floor so that a thin stream can still be repaired), and a bucket of a quarter
    // of a second of it so that a burst of requests after a gap is answered.
    internal static double RepairBytesPerSecond(int kbps) => Math.Max(32_000, Math.Max(8, kbps) * 125.0 * RepairShare);

    private TokenBucket RepairBucketOf(MediaGroup g)
    {
        lock (g.Gate)
        {
            if (g.RepairBucket != null) return g.RepairBucket;
            double rate = RepairBytesPerSecond(g.EffectiveKbps > 0 ? g.EffectiveKbps : g.Info.Kbps);
            return g.RepairBucket = new TokenBucket(Math.Max(16_000, rate * 0.25), rate);
        }
    }

    /// <summary>The stream now carries this much (the sharer lowered or raised its bitrate): the share repairs may use follows it.</summary>
    internal void SetEffectiveKbps(MediaGroup g, int kbps)
    {
        lock (g.Gate) { g.EffectiveKbps = kbps; g.RepairBucket = null; }
    }

    private async Task ResendPaced(PeerState peer, MediaGroup g, List<byte[]> packets, int freeCount, double rate)
    {
        var bucket = RepairBucketOf(g);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        long sent = 0;
        for (int i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            if (i >= freeCount)
            {
                double ahead = sent * 1000.0 / rate - System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (ahead > 2) { try { await Task.Delay((int)ahead, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; } }
            }
            if (!bucket.TryTake(packet.Length)) { lock (g.Gate) g.RepairsRefused++; continue; }
            // What a device passes on for others is limited so that it does not use all its upload for them; the stream it shares itself is its own (its first
            // sends are not charged either), so its repairs are only held to the share of the stream they may use.
            if (!g.IsRoot && !MediaBudget.TryTake(packet.Length, Environment.TickCount64)) { lock (g.Gate) g.Dropped++; continue; }
            try { peer.Connection.SendUnreliable(ChannelIds.Media, packet); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return; }
            lock (g.Gate) g.Retransmitted++;
            if (i >= freeCount) sent += packet.Length;
        }
    }

    // A packet that was missing has come. Counted one way wherever it came from, so that the parts add up to the whole. Call with the group's lock held.
    private static void NoteRecovered(MediaGroup g, uint seq)
    {
        if (!g.Missing.Remove(seq)) return;
        g.Recovered++;
        if (g.Asked.ContainsKey(seq)) g.RepairedAfterAsking++; else g.ArrivedLate++;
    }

    // Notes which packets of a one-way stream have arrived, and asks our parent for the ones that did not.
    private void TrackSeq(MediaGroup g, uint seq)
    {
        bool gap = false;
        lock (g.Gate)
        {
            long now = Environment.TickCount64;
            g.PacketsSeen++;
            if (!g.SeenAny) { g.SeenAny = true; g.HighestSeq = seq; return; }
            int ahead = (int)(seq - g.HighestSeq);
            if (ahead > 0)
            {
                if (ahead <= 256)
                    for (uint s = g.HighestSeq + 1; s != seq; s++) { g.Missing[s] = now; g.GapsNoticed++; gap = true; }
                else g.BigGaps++;
                g.HighestSeq = seq;
            }
            else NoteRecovered(g, seq);
        }
        if (gap) ScheduleNack(g);
    }

    internal const int MaxAsks = 4;

    /// <summary>The missing packets to ask the parent for now (at most 32), noting that they were asked for. Call with the group's lock held.</summary>
    internal static List<uint> SelectAsks(MediaGroup g, long now)
    {
        var want = g.Missing.Where(kv => now - kv.Value >= g.AskAfterMs && g.AskCount.GetValueOrDefault(kv.Key) < MaxAsks
                                         && now - g.Asked.GetValueOrDefault(kv.Key) >= 80 << Math.Max(0, g.AskCount.GetValueOrDefault(kv.Key) - 1)).Select(kv => kv.Key).Take(32).ToList();
        foreach (var seq in want) { g.Asked[seq] = now; g.AskCount[seq] = g.AskCount.GetValueOrDefault(seq) + 1; }
        return want;
    }

    private void ScheduleNack(MediaGroup g)
    {
        lock (g.Gate)
        {
            if (g.NackRunning) return;
            g.NackRunning = true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                for (int round = 0; ; round++)
                {
                    if (round > 0 || g.AskAfterMs > 0) await Task.Delay(40, _cts.Token).ConfigureAwait(false);
                    List<uint> want;
                    PeerId? parent;
                    lock (g.Gate)
                    {
                        long now = Environment.TickCount64;
                        foreach (var old in g.Missing.Where(kv => now - kv.Value > 1500).Select(kv => kv.Key).ToList()) { g.Missing.Remove(old); g.Asked.Remove(old); g.AskCount.Remove(old); g.GaveUp++; }
                        // Ending and clearing the flag happen together, so a gap noticed from now on starts a new round.
                        if (g.Missing.Count == 0) { g.NackRunning = false; g.Asked.Clear(); g.AskCount.Clear(); return; }
                        // Not again until the answer has had time to come, then a little longer each time, and only a few times: after 600 ms the
                        // frame has been given up on, and asking on every 80 ms for a packet that is not coming only adds to the traffic.
                        want = SelectAsks(g, now);
                        if (want.Count > 0) { g.NacksSent++; g.PacketsAsked += want.Count; }
                        parent = g.Parent;
                    }
                    if (want.Count > 0 && parent is { } p) SendMedia(p, g, new WireMedia { Op = "nack", Seqs = want.ToArray() });
                }
            }
            catch (OperationCanceledException) { lock (g.Gate) g.NackRunning = false; }
        });
    }

    // A replay is arriving: ask for the numbers it promised and left out. The packets come in order, so a number that is
    // missing below the highest one that has come is lost; waiting for the end would be too late, because the viewer
    // gives up on a frame after a quarter of a second. What is left at the end is asked for once it has gone quiet.
    private void OnMediaReplay(PeerState peer, MediaGroup g, WireMedia m)
    {
        if (m.Seqs is not { Length: 2 }) return;
        lock (g.Gate)
        {
            if (g.Parent != peer.Id) return;
            g.ReplayExpected = true;
            g.ReplayFirst = m.Seqs[0];
            g.ReplayLast = m.Seqs[1];
            g.ReplayMax = m.Seqs[0] - 1;
            g.ReplayGot = new HashSet<uint>();
            g.ReplayAsked.Clear();
            g.ReplayAskCount.Clear();
            g.LastReplayPacketAt = Environment.TickCount64;
            if (g.ReplayChecking) return;
            g.ReplayChecking = true;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                long started = Environment.TickCount64;
                while (Environment.TickCount64 - started < 5000)
                {
                    await Task.Delay(50, _cts.Token).ConfigureAwait(false);
                    List<uint> missing = new();
                    PeerId? parent;
                    bool finished = false;
                    lock (g.Gate)
                    {
                        long now = Environment.TickCount64;
                        bool quiet = now - g.LastReplayPacketAt >= 120;
                        // While it arrives, only what is behind the newest number; at the end, everything promised.
                        uint limit = quiet ? g.ReplayLast : g.ReplayMax - 2;
                        for (uint seq = g.ReplayFirst; (int)(limit - seq) >= 0 && missing.Count < 32; seq++)
                            if (!g.ReplayGot.Contains(seq) && g.ReplayAskCount.GetValueOrDefault(seq) < MaxAsks
                                && now - g.ReplayAsked.GetValueOrDefault(seq) >= 100 << Math.Max(0, g.ReplayAskCount.GetValueOrDefault(seq) - 1)) missing.Add(seq);
                        foreach (var seq in missing) { g.ReplayAsked[seq] = now; g.ReplayAskCount[seq] = g.ReplayAskCount.GetValueOrDefault(seq) + 1; }
                        if (missing.Count > 0) { g.NacksSent++; g.PacketsAsked += missing.Count; }
                        parent = g.Parent;
                        finished = quiet && missing.Count == 0 && !g.ReplayAsked.Keys.Any(q => !g.ReplayGot.Contains(q) && g.ReplayAskCount.GetValueOrDefault(q) < MaxAsks);
                    }
                    if (missing.Count > 0 && parent is { } p) SendMedia(p, g, new WireMedia { Op = "nack", Add = true, Seqs = missing.ToArray() });
                    if (finished) break;
                }
            }
            catch (OperationCanceledException) { }
            finally { lock (g.Gate) { g.ReplayExpected = false; g.ReplayChecking = false; } }
        });
    }

    // At the root: someone wants in. Say who they should attach to.
    private void OnMediaJoin(PeerState peer, MediaGroup g, WireMedia m)
    {
        if (!g.IsRoot) return;
        var exclude = (m.Exclude ?? Array.Empty<string>()).Take(32).Where(IsValidPeerId).Select(x => new PeerId(x)).ToHashSet();
        PeerId? place;
        PeerId? evicted = null;
        lock (g.Gate)
        {
            var reach = (m.Reach ?? Array.Empty<string>()).Take(MaxReach).Where(IsValidPeerId).Select(x => new PeerId(x)).ToHashSet();
            place = ChoosePlace(g, peer.Id, exclude, reach, FanoutOf(g), rootRelayed: peer.Connection.IsRelayed);
            long now = Environment.TickCount64;
            g.JoinAsked[peer.Id] = (g.JoinAsked.TryGetValue(peer.Id, out var asked) ? asked.First : now, now);
            // No room, and the one asking can pass the stream on: if the sharer's own places are held by members who
            // cannot, one of them steps aside. It asks again and is placed under someone who can carry it.
            if (place == null && m.Cap > 0 && !g.Children.ContainsKey(peer.Id))
            {
                evicted = g.Children.Where(kv => kv.Value.Cap == 0).Select(kv => (PeerId?)kv.Key).FirstOrDefault();
                if (evicted is { } gone)
                {
                    g.Children.Remove(gone);
                    g.Map.Remove(gone);
                    place = g.Info.Root;
                }
            }
        }
        if (evicted is { } leaving) SendMedia(leaving, g, new WireMedia { Op = "leave" });
        SendMedia(peer.Id, g, new WireMedia { Op = "place", Parent = place?.Value ?? "" });
    }

    // A member with a free place that the joiner is directly connected to, and failing that any; the shallowest of those,
    // or the root itself, which counts as one the joiner is not connected to when it only reaches it through a member. Never someone under the joiner, which would make a loop. A joiner that cannot be reached from
    // outside (behind a symmetric router) otherwise spends many seconds trying to connect to a parent it was never in touch with.
    internal static PeerId? ChoosePlace(MediaGroup g, PeerId joiner, HashSet<PeerId> exclude, HashSet<PeerId>? reach = null, int? rootPlaces = null, bool rootRelayed = false)
    {
        var barred = new HashSet<PeerId> { joiner };
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var (id, node) in g.Map)
                if (!barred.Contains(id) && barred.Contains(node.Parent)) { barred.Add(id); grew = true; }
        }

        int DepthOf(PeerId id)
        {
            int depth = 0;
            for (var cur = id; cur != g.Info.Root; depth++)
            {
                if (depth > 32 || !g.Map.TryGetValue(cur, out var n)) return -1;
                cur = n.Parent;
            }
            return depth;
        }

        PeerId? best = null;
        (int Unreached, int Depth, int Free, string Id) bestKey = default;
        void Consider(PeerId id, int depth, int cap)
        {
            if (barred.Contains(id) || exclude.Contains(id) || depth < 0) return;
            int free = cap - g.Map.Values.Count(n => n.Parent == id);
            if (free <= 0) return;
            bool unreached = id == g.Info.Root ? rootRelayed : reach != null && !reach.Contains(id);
            var key = (unreached ? 1 : 0, depth, -free, id.Value);
            if (best == null || key.CompareTo(bestKey) < 0) { best = id; bestKey = key; }
        }

        Consider(g.Info.Root, 0, rootPlaces ?? g.RootFanout);
        foreach (var (id, node) in g.Map) Consider(id, DepthOf(id), node.Cap);
        return best;
    }

    // We asked the root where to attach.
    private void OnMediaPlace(PeerState peer, MediaGroup g, WireMedia m)
    {
        if (peer.Id != g.Info.Root || g.IsRoot) return;
        PeerId? parent = IsValidPeerId(m.Parent ?? "") ? new PeerId(m.Parent!) : null;
        long now = Environment.TickCount64;
        lock (g.Gate)
        {
            if (!g.Joined || g.Parent != null) return;
            if (parent == null)
            {
                // No room anywhere that we have not ruled out. The ones we gave up on may be fine again (a network
                // blip looks like a dead parent), and they are all there is, so they get another chance.
                g.Placed = null;
                // Just after losing a member we sat under, "no room" most likely means the sharer has not noticed yet and still
                // counts its place as taken. Go on ruling that member out, or we are sent straight back under it, and ask again shortly.
                if (g.LostAt != 0 && now - g.LostAt < (long)(_options.MediaEdgeTimeout.TotalMilliseconds * 1.5))
                {
                    g.LastRequestAt = now;
                    return;
                }
                g.Exclude.Clear();
                g.LastRequestAt = now + 1500;
                return;
            }
            g.Placed = parent;
            g.PlacedAt = now;
            g.AttachAskedAt = 0;
            g.LastRequestAt = 0;
        }
        AdvanceMedia(g);
    }

    // Someone wants to attach under us.
    private void OnMediaAttach(PeerState peer, MediaGroup g, WireMedia m)
    {
        int cap = Math.Clamp(m.Cap, 0, 64);
        bool accept;
        lock (g.Gate)
        {
            bool already = g.Children.ContainsKey(peer.Id);
            accept = (g.IsRoot || g.Parent != null) && peer.Id != g.Parent && (already || g.Children.Count < FanoutOf(g))
                && !TooBigForServer(g, peer.Connection);
            if (accept) g.Children[peer.Id] = new ChildLink { HeardAt = Environment.TickCount64, Cap = cap };
        }
        SendMedia(peer.Id, g, new WireMedia { Op = accept ? "ok" : "refuse" });
        if (!accept) return;
        _pinned[peer.Id.Value] = 0;
        ReportLink(g, peer.Id, add: true, cap);
        ReplayCache(g, peer);
    }

    private void OnMediaOk(PeerState peer, MediaGroup g)
    {
        bool wanted;
        lock (g.Gate)
        {
            wanted = g.Joined && !g.IsRoot && g.Parent == null && g.Placed == peer.Id;
            if (wanted)
            {
                g.Parent = peer.Id;
                g.ParentHeardAt = Environment.TickCount64;
                g.Placed = null;
                g.AttachDialSince = g.UnreachableSince = g.LostAt = 0;
                g.Exclude.Clear();
                g.Suspect = false;
                g.ServerBlocked = false;
                g.ServerRefusals = 0;
            }
        }
        if (!wanted) { SendMedia(peer.Id, g, new WireMedia { Op = "leave" }); return; }
        _pinned[peer.Id.Value] = 0;
        SendMedia(peer.Id, g, new WireMedia { Op = "ping" });
    }

    private void OnMediaRefuse(PeerState peer, MediaGroup g)
    {
        lock (g.Gate)
        {
            if (g.Placed != peer.Id) return;
            g.Exclude.Add(peer.Id);
            g.ExcludeSince = Environment.TickCount64;
            g.Placed = null;
            g.LastRequestAt = 0;
        }
        AdvanceMedia(g);
    }

    private void OnMediaLeave(PeerState peer, MediaGroup g)
    {
        bool wasChild, wasParent = false;
        lock (g.Gate)
        {
            wasChild = g.Children.Remove(peer.Id);
            if (g.Parent == peer.Id) { g.Parent = null; g.LastRequestAt = 0; wasParent = true; }
        }
        if (wasChild) ReportLink(g, peer.Id, add: false, 0);
        if (wasParent) AdvanceMedia(g);
    }

    private void OnMediaPing(PeerState peer, MediaGroup g)
    {
        bool known;
        lock (g.Gate)
        {
            long now = Environment.TickCount64;
            known = g.Parent == peer.Id || g.Children.ContainsKey(peer.Id);
            if (g.Parent == peer.Id) g.ParentHeardAt = now;
            else if (g.Children.TryGetValue(peer.Id, out var child)) child.HeardAt = now;
        }
        // They think we are neighbours and we do not: tell them, so they stop and find another way.
        if (!known) SendMedia(peer.Id, g, new WireMedia { Op = "leave" });
    }

    // ---- keeping the root's picture of the tree up to date ----------------------------------

    private void ReportLink(MediaGroup g, PeerId child, bool add, int cap)
    {
        var body = new WireMedia { Op = "link", Parent = Id.Value, Child = child.Value, Cap = cap, Add = add };
        ApplyOrForwardLink(g, body);
    }

    private void OnMediaLink(PeerState peer, MediaGroup g, WireMedia m)
    {
        lock (g.Gate) if (!g.Children.ContainsKey(peer.Id)) return;
        if (!IsValidPeerId(m.Parent ?? "") || !IsValidPeerId(m.Child ?? "")) return;
        ApplyOrForwardLink(g, m);
    }

    private void ApplyOrForwardLink(MediaGroup g, WireMedia body)
    {
        PeerId parent = new(body.Parent!), child = new(body.Child!);
        PeerId? up;
        lock (g.Gate)
        {
            up = g.Parent;
            if (g.IsRoot)
            {
                if (body.Add) { g.Map[child] = new MapNode(parent, Math.Clamp(body.Cap, 0, 64)); g.JoinAsked.Remove(child); }
                // A late removal must not undo a newer placement.
                else if (g.Map.TryGetValue(child, out var node) && node.Parent == parent) g.Map.Remove(child);
                return;
            }
        }
        if (up is { } next) SendMedia(next, g, new WireMedia { Op = "link", Parent = body.Parent, Child = body.Child, Cap = body.Cap, Add = body.Add });
    }

    // The reports up the tree are second-hand: a member can only mislead where newcomers are placed, but the root does not have to
    // take it. Every so often it asks a few members it is connected to who they sit under, and what they say about themselves wins.
    private const int AuditBatch = 8;

    private void AuditMap(MediaGroup g, long now)
    {
        List<PeerId> ask;
        lock (g.Gate)
        {
            if (now - g.AuditAt < (long)_options.MediaAuditInterval.TotalMilliseconds) return;
            g.AuditAt = now;
            DropFalseRootChildren(g);
            if (g.Map.Count == 0) return;
            var members = g.Map.Keys.OrderBy(k => k.Value, StringComparer.Ordinal).ToList();
            ask = Enumerable.Range(0, Math.Min(AuditBatch, members.Count)).Select(i => members[(g.AuditCursor + i) % members.Count]).ToList();
            g.AuditCursor = (g.AuditCursor + ask.Count) % members.Count;
        }
        foreach (var id in ask) SendMedia(id, g, new WireMedia { Op = "audit" });
    }

    // The root knows its own children first-hand: a member the map puts directly under it, that it did not take on, is not there.
    internal static void DropFalseRootChildren(MediaGroup g)
    {
        foreach (var (id, node) in g.Map.ToList())
            if (node.Parent == g.Info.Root && !g.Children.ContainsKey(id)) g.Map.Remove(id);
    }

    // The root asks: say who you sit under.
    private void OnMediaAudit(PeerState peer, MediaGroup g)
    {
        if (g.IsRoot || peer.Id != g.Info.Root) return;
        string parent;
        lock (g.Gate) parent = g.Joined && g.Parent is { } p ? p.Value : "";
        SendMedia(peer.Id, g, new WireMedia { Op = "here", Parent = parent, Cap = FanoutOf(g) });
    }

    private void OnMediaHere(PeerState peer, MediaGroup g, WireMedia m)
    {
        if (!g.IsRoot) return;
        PeerId? parent = IsValidPeerId(m.Parent ?? "") ? new PeerId(m.Parent!) : null;
        lock (g.Gate) ReconcileMap(g, peer.Id, parent, m.Cap);
    }

    /// <summary>
    /// Sets what the root believes about a member to what the member itself says: not attached (<paramref name="parent"/> null)
    /// takes it off the map, and a different parent replaces the old one. Someone who says they sit directly under the sharer
    /// has to be one of the sharer's own children.
    /// </summary>
    internal static void ReconcileMap(MediaGroup g, PeerId member, PeerId? parent, int cap)
    {
        if (member == g.Info.Root) return;
        if (parent is not { } p || p == member || (p == g.Info.Root && !g.Children.ContainsKey(member))) { g.Map.Remove(member); return; }
        g.Map[member] = new MapNode(p, Math.Clamp(cap, 0, 64));
    }

    // ---- upkeep -----------------------------------------------------------------------------

    private void MaintainMedia(ChatRoom room, long now)
    {
        long edge = (long)_options.MediaEdgeTimeout.TotalMilliseconds;
        bool removedAny = false;
        foreach (var g in room.Media.Values.ToList())
        {
            if (!g.IsRoot && now - g.AnnSeenAt > LifetimeMs(g))
            {
                RemoveMediaGroup(g);
                removedAny = true;
                continue;
            }
            if (g.IsRoot && now - g.LastAnnouncedAt >= AnnounceIntervalOf(g).TotalMilliseconds) SendMediaAnnounce(room, g, active: true);
            if (g.IsRoot) AuditMap(g, now);

            List<PeerId> deadChildren = new(), neighbours;
            PeerId? deadParent = null;
            lock (g.Gate)
            {
                if (!g.Joined && !g.IsRoot) continue;
                foreach (var (id, child) in g.Children)
                    if (now - child.HeardAt > edge) deadChildren.Add(id);
                foreach (var id in deadChildren) g.Children.Remove(id);
                if (g.Parent is { } parent && now - g.ParentHeardAt > edge)
                {
                    deadParent = parent;
                    g.Parent = null;
                    g.Exclude.Add(parent);
                    g.ExcludeSince = now;
                    g.LostAt = parent == g.Info.Root ? 0 : now;
                    g.Placed = null;
                    g.LastRequestAt = 0;
                }
                neighbours = Neighbours(g);
            }
            foreach (var id in deadChildren) ReportLink(g, id, add: false, 0);
            if (deadParent is { } lost) SendMedia(lost, g, new WireMedia { Op = "leave" });
            foreach (var id in neighbours) SendMedia(id, g, new WireMedia { Op = "ping" });
            MaintainQuality(g, now);
            AdvanceMedia(g);
        }
        if (removedAny) room.RaiseMediaChanged();
    }

    // A connection closed: if it was a neighbour in a tree, deal with it now instead of waiting for the timeout.
    private void MediaPeerGone(PeerId id)
    {
        foreach (var room in _rooms.Values)
            foreach (var g in room.Media.Values)
            {
                bool wasChild, wasParent = false;
                lock (g.Gate)
                {
                    wasChild = g.Children.Remove(id);
                    if (g.Parent == id)
                    {
                        wasParent = true;
                        g.Parent = null;
                        g.Exclude.Add(id);
                        g.ExcludeSince = Environment.TickCount64;
                        g.LostAt = id == g.Info.Root ? 0 : g.ExcludeSince;
                        g.Placed = null;
                        g.LastRequestAt = 0;
                    }
                }
                if (wasChild) ReportLink(g, id, add: false, 0);
                if (wasParent) AdvanceMedia(g);
            }
    }

    // ---- the packets ------------------------------------------------------------------------

    internal void PublishMedia(MediaGroup g, ReadOnlySpan<byte> payload, bool isKey)
    {
        if (payload.Length == 0 || payload.Length > MediaWire.MaxPayload(g.Info.Signed)) throw new ArgumentException("The packet is empty or too large.", nameof(payload));
        if (g.Info.Signed && !g.IsRoot) throw new InvalidOperationException("Only the sharer sends in this stream.");
        if (!g.Info.Upstream && !g.IsRoot) throw new InvalidOperationException("Only the sharer sends in this stream.");
        uint seq;
        lock (g.Gate) seq = ++g.Seq;
        var packet = MediaWire.Pack(g.Tag, MediaWire.Origin8(Id), seq, MediaWire.DefaultHops, isKey, payload, g.Info.Signed ? _identity : null);
        PublishPacket(g, packet, seq, isKey);
    }

    /// <summary>Set to false to sign every packet of the streams started after, as a version from before lists did (tests).</summary>
    internal bool ListedStreams { get; set; } = true;

    /// <summary>
    /// The packets for one list of a stream that signs lists: the list first, then the packets it vouches for, numbered after it. The caller sends them in
    /// this order with <see cref="PublishPacket"/>. <paramref name="isKey"/>: they begin a key frame.
    /// </summary>
    internal List<(byte[] Packet, uint Seq, bool Key)> PackListed(MediaGroup g, IReadOnlyList<byte[]> payloads, bool isKey)
    {
        uint first;
        lock (g.Gate) { first = g.Seq + 1; g.Seq += (uint)payloads.Count + 1; }
        var origin = MediaWire.Origin8(Id);
        var packets = new List<byte[]>(payloads.Count);
        for (int i = 0; i < payloads.Count; i++)
            packets.Add(MediaWire.PackListed(g.Tag, origin, first + 1 + (uint)i, MediaWire.DefaultHops, payloads[i]));
        var all = new List<(byte[], uint, bool)> { (MediaWire.PackList(g.Tag, origin, first, MediaWire.DefaultHops, isKey, packets, _identity), first, isKey) };
        for (int i = 0; i < packets.Count; i++) all.Add((packets[i], first + 1 + (uint)i, false));
        return all;
    }

    internal void PublishPacket(MediaGroup g, byte[] packet, uint seq, bool isKey)
    {
        Remember(g, packet, seq, isKey);
        StoreRecent(g, seq, packet);
        SendToNeighbours(g, packet, except: null, charge: false);
    }

    // Passing a packet on costs some of what this device forwards for others. When that runs short, voice frames that their senders call
    // silence (a pause, or noise) are the first to go: they may only use the budget while half of it is left, so the people who are talking
    // get through. Voice that says nothing about itself (an older version) is treated as speech.
    private bool TakeForwardBudget(MediaGroup g, byte[] packet)
    {
        var budget = MediaBudget;
        bool silence = g.Kind == "voice" && VoicePacket.SaysSilence(packet.AsSpan(MediaWire.HeaderSize));
        return budget.TryTake(packet.Length, Environment.TickCount64, silence ? budget.Capacity / 2 : 0);
    }

    private void SendToNeighbours(MediaGroup g, byte[] packet, PeerId? except, bool charge)
    {
        List<PeerId> targets;
        lock (g.Gate) targets = Neighbours(g);
        foreach (var id in targets)
        {
            if (id == except || !TryPeer(id, out var state)) continue;
            if (charge && !TakeForwardBudget(g, packet))
            {
                lock (g.Gate) g.Dropped++;
                continue;
            }
            try { state.Connection.SendUnreliable(ChannelIds.Media, packet); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { continue; }
            if (charge) lock (g.Gate) g.Forwarded++;
        }
    }

    // The packets since the last key, so a newcomer can start straight away without asking the sharer for another key.
    private void Remember(MediaGroup g, byte[] packet, uint seq, bool isKey)
    {
        if (g.Kind == "voice") return;
        lock (g.Gate)
        {
            if (isKey)
            {
                // A key that turns up late (given again after a loss) is not a new start.
                if (g.CacheHasKey && (int)(seq - g.CacheKeySeq) <= 0) return;
                g.Cache.Clear();
                g.CacheBytes = 0;
                g.CacheHasKey = true;
                g.CacheKeySeq = g.CacheMaxSeq = seq;
            }
            else if (!g.CacheHasKey || (int)(seq - g.CacheKeySeq) < 0) return;
            if (g.Cache.ContainsKey(seq)) return;
            if (g.CacheBytes + packet.Length > MaxCacheBytes) { g.Cache.Clear(); g.CacheBytes = 0; g.CacheHasKey = false; return; }
            g.Cache[seq] = packet;
            g.CacheBytes += packet.Length;
            if ((int)(seq - g.CacheMaxSeq) > 0) g.CacheMaxSeq = seq;
        }
    }

    /// <summary>How long a packet is kept to give again. A viewer asks for a missing packet for about 600 ms, so this is well past that.</summary>
    internal const int RecentKeepMs = 2000;

    /// <summary>The most packets kept to give again, whatever their age (about 5 MB), so a very fast stream cannot fill the memory.</summary>
    internal const int RecentMaxPackets = 4500;

    // The packets of the last couple of seconds of a one-way stream, for children that missed one. Kept by age, not by count: a count of 600
    // was under a second at 6 Mbit/s, and most of what a viewer asked for was already gone.
    private void StoreRecent(MediaGroup g, uint seq, byte[] packet)
    {
        if (g.Info.Upstream) return;
        KeepRecent(g, seq, packet, Environment.TickCount64);
    }

    internal static void KeepRecent(MediaGroup g, uint seq, byte[] packet, long now)
    {
        lock (g.Gate)
        {
            if (!g.Recent.TryAdd(seq, packet)) return;
            g.RecentOrder.Enqueue((seq, now));
            while (g.RecentOrder.Count > 0 && (g.RecentOrder.Count > RecentMaxPackets || now - g.RecentOrder.Peek().At > RecentKeepMs))
                g.Recent.Remove(g.RecentOrder.Dequeue().Seq);
        }
    }

    // Gives a neighbour the packets since the last key, a few at a time: a long burst overflows the receiver's buffer
    // and loses the very packets that were meant to make up for a loss.
    private void ReplayCache(MediaGroup g, PeerState to)
    {
        byte[][] packets;
        uint first, last;
        lock (g.Gate)
        {
            if (!g.CacheUsable) return;
            packets = g.Cache.OrderBy(kv => (int)(kv.Key - g.CacheKeySeq)).Select(kv => kv.Value).ToArray();
            first = g.CacheKeySeq;
            last = g.CacheMaxSeq;
        }
        if (packets.Length == 0) return;
        // Said first on the reliable connection, so the other side knows exactly which numbers to expect.
        SendMedia(to.Id, g, new WireMedia { Op = "replay", Seqs = new[] { first, last } });
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < packets.Length; i++)
                {
                    // Marked as a replay: the receiver may have had these numbers before, and needs them again to start over.
                    var packet = (byte[])packets[i].Clone();
                    packet[0] |= MediaWire.ReplayFlag;
                    try { to.Connection.SendUnreliable(ChannelIds.Media, packet); }
                    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return; }
                    if ((i + 1) % 12 == 0) await Task.Delay(10, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private long _mediaOverLimit;

    /// <summary>How many stream packets have been dropped as over a neighbour's limit (for tests and the diagnostics).</summary>
    internal long MediaPacketsOverLimit => Interlocked.Read(ref _mediaOverLimit);

    // Before anything is done with a packet: checking its signature, keeping it and passing it on all cost more than it cost to send.
    private bool AdmitMedia(MediaGroup g, PeerId from, int bytes)
    {
        bool first;
        lock (g.Gate)
        {
            if (!g.Allowances.TryGetValue(from, out var allowance) || allowance.Kbps != g.Info.Kbps)
                g.Allowances[from] = allowance = new MediaAllowance(_options.Limits, g.Info.Kbps);
            if (allowance.Admit(bytes)) return true;
            first = g.OverLimitLogged.Add(from);
        }
        Interlocked.Increment(ref _mediaOverLimit);
        if (first) _options.Log?.Invoke($"{from.Short} sends a stream far faster than it was announced; dropping what is over the limit");
        return false;
    }

    private void OnMediaData(PeerConnection conn, byte channel, ReadOnlyMemory<byte> data, bool reliable)
    {
        if (reliable || conn.RemoteId is not { } from) return;
        var span = data.Span;
        if (!MediaWire.TryParseHeader(span, out var tag, out var origin, out var seq, out var hops, out var isKey, out var isReplay)) return;
        if (!_mediaByTag.TryGetValue(tag, out var g)) return;

        bool isList = MediaWire.IsList(span), listed = MediaWire.IsListed(span);
        if ((isList || listed) && !g.Listed) return;
        int tail = g.Info.Signed && !listed ? MediaWire.SignatureSize : 0;
        if (span.Length <= MediaWire.HeaderSize + tail) return;
        bool oneWay = !g.Info.Upstream;
        lock (g.Gate)
        {
            // Only our neighbours in the tree may send us this, and in a one-way stream only the root may be the source.
            if (g.Parent != from && !g.Children.ContainsKey(from)) return;
            if (oneWay && origin != MediaWire.Origin8(g.Info.Root)) return;
        }
        if (!AdmitMedia(g, from, span.Length)) return;
        if (listed)
        {
            // Only from above: what waits for its list is kept, and there is room for only so much of it.
            lock (g.Gate) if (g.Parent != from) return;
            switch (g.Lists.Offer(seq, span, Environment.TickCount64))
            {
                case PacketLists.Verdict.Bad: return;
                case PacketLists.Verdict.Held:
                    // Counted as come, so that a list that was lost shows as a gap and is asked for.
                    if (!isReplay) TrackSeq(g, seq);
                    return;
            }
        }
        else if (g.Info.Signed)
        {
            var signed = MediaWire.SignedBytes(span[..(span.Length - tail)]);
            if (!g.RootCheck.Verify(signed, span[^tail..])) return;
        }

        TakeMedia(g, from, data.ToArray(), tail, track: true);
        if (!isList) return;
        // What had come before this list and was waiting for it. It follows the list, here and to those below.
        foreach (var held in g.Lists.Take(seq, span[MediaWire.HeaderSize..^tail], Environment.TickCount64))
            TakeMedia(g, from, held, 0, track: false);
    }

    // A packet that has been found to be the sharer's (in a signed stream): kept, handed to whoever watches here, and passed on. <paramref name="packet"/> is this
    // method's to keep. <paramref name="track"/>: its number has not been counted yet (one that waited for its list was counted when it came).
    private void TakeMedia(MediaGroup g, PeerId from, byte[] packet, int tail, bool track)
    {
        if (!MediaWire.TryParseHeader(packet, out _, out var origin, out var seq, out var hops, out var isKey, out var isReplay)) return;
        bool isList = MediaWire.IsList(packet);

        lock (g.Gate)
        {
            if (!g.Windows.TryGetValue(origin, out var window)) g.Windows[origin] = window = new SeqWindow();
            if (!isReplay && !window.Accept(seq)) { g.Duplicates++; return; }
            if (g.Parent == from) g.ParentHeardAt = Environment.TickCount64;
            else if (g.Children.TryGetValue(from, out var child)) child.HeardAt = Environment.TickCount64;
        }

        // What we keep for others is the packet as it was first sent, not as it happened to reach us.
        if (isReplay)
        {
            packet[0] &= unchecked((byte)~MediaWire.ReplayFlag);
            lock (g.Gate)
            {
                NoteRecovered(g, seq);
                if (g.ReplayExpected)
                {
                    g.ReplayGot.Add(seq);
                    g.LastReplayPacketAt = Environment.TickCount64;
                    if ((int)(seq - g.ReplayMax) > 0 && (int)(seq - g.ReplayLast) <= 0) g.ReplayMax = seq;
                }
            }
        }
        Remember(g, packet, seq, isKey);
        StoreRecent(g, seq, packet);
        if (!g.Info.Upstream && !isReplay && track) TrackSeq(g, seq);

        Action<MediaPacket>? deliver;
        bool joined;
        lock (g.Gate) { deliver = g.Deliver; joined = g.Joined; }
        if (!isList && joined && deliver != null && ResolveMediaOrigin(g, origin) is { } who && who != Id && !IsBlocked(who))
        {
            var payload = new ReadOnlyMemory<byte>(packet, MediaWire.HeaderSize, packet.Length - MediaWire.HeaderSize - tail);
            lock (g.Gate) g.Delivered++;
            try { deliver(new MediaPacket(who, payload, isKey, seq)); }
            catch (Exception ex) { _options.Log?.Invoke($"a stream handler failed: {ex.Message}"); }
        }

        if (hops > 1 && !isReplay)
        {
            var onward = (byte[])packet.Clone();
            onward[17] = (byte)(hops - 1);
            SendToNeighbours(g, onward, except: from, charge: true);
        }
    }

    // Packets carry a short form of the sender's id; find who it is among the people we know in the room.
    private PeerId? ResolveMediaOrigin(MediaGroup g, ulong origin)
    {
        lock (g.Gate) if (g.Origins.TryGetValue(origin, out var known)) return known;
        PeerId? found = null;
        if (MediaWire.Origin8(g.Info.Root) == origin) found = g.Info.Root;
        else if (MediaWire.Origin8(Id) == origin) found = Id;
        else
        {
            var room = g.Room;
            var candidates = room.MemberStates.Keys.ToList();
            lock (room.IndirectGate)
            {
                candidates.AddRange(room.Voice.Keys);
                candidates.AddRange(room.Presence.Keys);
            }
            candidates.AddRange(room.Indirect.Keys);
            foreach (var id in candidates)
                if (MediaWire.Origin8(id) == origin) { found = id; break; }
        }
        if (found is { } f) lock (g.Gate) g.Origins[origin] = f;
        return found;
    }
}
