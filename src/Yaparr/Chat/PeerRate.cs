namespace Yaparr.Chat;

/// <summary>
/// How much one connected peer may send us before the excess is dropped. Anyone who can reach us can open a
/// connection, and every member of a room can write to all the others, so no one peer gets to use unlimited time,
/// memory or bandwidth of the rest. A rate is what a peer may keep up; a burst is what it may send at once.
/// </summary>
public sealed class PeerLimits
{
    /// <summary>Chat frames of any kind.</summary>
    public int FramesBurst { get; init; } = 300;
    public double FramesPerSecond { get; init; } = 150;

    /// <summary>
    /// Bytes of chat data. The burst has to hold what catching up sends at once (500 messages of a room, each some 5 KB with its post-quantum signature,
    /// for several rooms), so it is generous.
    /// </summary>
    public long BytesBurst { get; init; } = 24 * 1024 * 1024;
    public double BytesPerSecond { get; init; } = 2 * 1024 * 1024;

    /// <summary>Chat messages, direct and in rooms (messages that others send through this peer count too).</summary>
    public int MessagesBurst { get; init; } = 40;
    public double MessagesPerSecond { get; init; } = 10;

    /// <summary>Soundboard sounds being played.</summary>
    public int PlaysBurst { get; init; } = 20;
    public double PlaysPerSecond { get; init; } = 10;

    /// <summary>Soundboard lists, which make us download files.</summary>
    public int SoundListsBurst { get; init; } = 20;
    public double SoundListsPerSecond { get; init; } = 2;

    /// <summary>GIF shelf lists: one statement is sent for each picture added, and people add several at once, so the burst is wide.</summary>
    public int GifListsBurst { get; init; } = 250;
    public double GifListsPerSecond { get; init; } = 20;

    /// <summary>Pinned-message lists: one statement per pin or unpin, so a few at a time.</summary>
    public int PinListsBurst { get; init; } = 60;
    public double PinListsPerSecond { get; init; } = 5;

    /// <summary>Lists of room admins, each statement in them costing a signature check.</summary>
    public int RoleListsBurst { get; init; } = 10;
    public double RoleListsPerSecond { get; init; } = 1;

    /// <summary>Lists of bans and deletions by admins; one statement is sent for each, so the burst allows an admin to clear a run of messages.</summary>
    public int ModListsBurst { get; init; } = 30;
    public double ModListsPerSecond { get; init; } = 5;

    /// <summary>The watch playlist and what goes with it (requests to the streamer and their answers): a few at a time, and people browse a library quickly.</summary>
    public int PlaylistBurst { get; init; } = 60;
    public double PlaylistPerSecond { get; init; } = 10;

    /// <summary>Typing beacons: a sender makes one every few seconds for each room or chat, so a little over that is plenty.</summary>
    public int TypingBurst { get; init; } = 20;
    public double TypingPerSecond { get; init; } = 2;

    /// <summary>
    /// Voice packets sent straight to us. A speaker sends about 50 a second; the burst takes what was held up while a connection stalled. What is over is
    /// dropped, and nothing more: a call is not cut off over a limit.
    /// </summary>
    public int VoiceBurst { get; init; } = 500;
    public double VoicePerSecond { get; init; } = 200;

    /// <summary>
    /// What one neighbour in a stream's tree may send of that stream: <see cref="MediaHeadroom"/> times the bitrate the stream was announced with (key frames,
    /// repairs and pacing all come on top of it), and never less than <see cref="MediaBytesPerSecond"/> and <see cref="MediaPacketsPerSecond"/>, with two
    /// seconds' worth at once. What is over is dropped before it is checked or passed on.
    /// </summary>
    public double MediaHeadroom { get; init; } = 4;
    public long MediaBytesPerSecond { get; init; } = 2 * 1024 * 1024;
    public double MediaPacketsPerSecond { get; init; } = 8000;

    /// <summary>A peer that has this many frames dropped within <see cref="DropWindow"/> is disconnected.</summary>
    public int DropsBeforeClose { get; init; } = 500;
    public TimeSpan DropWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A peer that was disconnected for flooding is refused when it connects again for this long, and for twice as long (up to <see cref="BanLongest"/>) each
    /// time it floods again soon after (see <see cref="FloodBans"/>). Zero turns the ban off.
    /// </summary>
    public TimeSpan BanFirst { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan BanLongest { get; init; } = TimeSpan.FromHours(1);
}

internal sealed class TokenBucket
{
    private readonly double _capacity;
    private readonly double _perMs;
    private readonly object _gate = new();
    private double _tokens;
    private long _last;

    public TokenBucket(double capacity, double perSecond)
    {
        _capacity = capacity;
        _perMs = perSecond / 1000;
        _tokens = capacity;
        _last = Environment.TickCount64;
    }

    /// <summary>The most the bucket holds.</summary>
    public double Capacity => _capacity;

    /// <summary>Takes <paramref name="cost"/> if the bucket has it, and, for something that may only use what is spare, leaves at least <paramref name="keep"/> in it.</summary>
    public bool TryTake(double cost = 1, long? now = null, double keep = 0)
    {
        lock (_gate)
        {
            long t = now ?? Environment.TickCount64;
            _tokens = Math.Min(_capacity, _tokens + Math.Max(0, t - _last) * _perMs);
            _last = t;
            // A request bigger than the bucket could never be allowed, so it takes the whole bucket instead.
            cost = Math.Min(cost, _capacity);
            if (_tokens < cost + keep) return false;
            _tokens -= cost;
            return true;
        }
    }
}

/// <summary>What one neighbour in a stream's tree may send of it (see <see cref="PeerLimits.MediaHeadroom"/>).</summary>
internal sealed class MediaAllowance
{
    private const double BurstSeconds = 2;
    private readonly TokenBucket _bytes, _packets;

    /// <summary>The stream's announced bitrate the allowance was sized for.</summary>
    public int Kbps { get; }

    public MediaAllowance(PeerLimits limits, int kbps)
    {
        Kbps = kbps;
        double bytes = Math.Max(limits.MediaBytesPerSecond, kbps * 125.0 * limits.MediaHeadroom);
        // Video packets are about a kilobyte, voice a tenth or two of that.
        double packets = Math.Max(limits.MediaPacketsPerSecond, bytes / 400);
        _bytes = new(bytes * BurstSeconds, bytes);
        _packets = new(packets * BurstSeconds, packets);
    }

    public bool Admit(int bytes, long? now = null) => _packets.TryTake(1, now) && _bytes.TryTake(bytes, now);
}

/// <summary>The allowances of one peer.</summary>
internal sealed class PeerRate
{
    private readonly PeerLimits _limits;
    private readonly TokenBucket _frames, _bytes, _messages, _plays, _soundLists, _gifLists, _pinLists, _roleLists, _modLists, _playlist, _typing;
    private readonly object _gate = new();
    private long _windowStart;
    private int _dropped;

    public PeerRate(PeerLimits limits)
    {
        _limits = limits;
        _frames = new(limits.FramesBurst, limits.FramesPerSecond);
        _bytes = new(limits.BytesBurst, limits.BytesPerSecond);
        _messages = new(limits.MessagesBurst, limits.MessagesPerSecond);
        _plays = new(limits.PlaysBurst, limits.PlaysPerSecond);
        _soundLists = new(limits.SoundListsBurst, limits.SoundListsPerSecond);
        _gifLists = new(limits.GifListsBurst, limits.GifListsPerSecond);
        _pinLists = new(limits.PinListsBurst, limits.PinListsPerSecond);
        _roleLists = new(limits.RoleListsBurst, limits.RoleListsPerSecond);
        _modLists = new(limits.ModListsBurst, limits.ModListsPerSecond);
        _playlist = new(limits.PlaylistBurst, limits.PlaylistPerSecond);
        _typing = new(limits.TypingBurst, limits.TypingPerSecond);
    }

    public bool AdmitFrame(int bytes) => _frames.TryTake() && _bytes.TryTake(bytes);
    public bool AdmitBytes(int bytes) => _bytes.TryTake(bytes);
    public bool AdmitMessages(int count) => _messages.TryTake(count);
    public bool AdmitPlay() => _plays.TryTake();
    public bool AdmitSoundList() => _soundLists.TryTake();
    public bool AdmitGifList() => _gifLists.TryTake();
    public bool AdmitPinList() => _pinLists.TryTake();
    public bool AdmitRoleList() => _roleLists.TryTake();
    public bool AdmitModList() => _modLists.TryTake();
    public bool AdmitPlaylist() => _playlist.TryTake();
    public bool AdmitTyping() => _typing.TryTake();

    /// <summary>Notes a dropped frame. Returns true once the peer has dropped so many in a short time that it should be disconnected.</summary>
    public bool RecordDrop(out int total)
    {
        lock (_gate)
        {
            long now = Environment.TickCount64;
            if (now - _windowStart > _limits.DropWindow.TotalMilliseconds) { _windowStart = now; _dropped = 0; }
            total = ++_dropped;
            return _dropped >= _limits.DropsBeforeClose;
        }
    }
}
