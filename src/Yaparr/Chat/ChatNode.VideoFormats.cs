using System.Collections.Concurrent;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>
/// The video formats a device can play beyond H.264 and VP8, which every Yaparr can. Said to the people we are connected to, so that someone sharing
/// a screen does not send one of them a format it cannot show. A version that says nothing (an older one) counts as playing none of these.
/// </summary>
[Flags]
public enum VideoFormats
{
    None = 0,
    H265 = 1,
    Av1 = 2,
    All = H265 | Av1,
}

public sealed partial class ChatNode
{
    private int _screenDecodes;
    // What each device last said it can play; kept while it is away, since it may still be in a stream's tree.
    private readonly ConcurrentDictionary<PeerId, VideoFormats> _peerDecodes = new();

    /// <summary>What this device can play. Set it once the decoders are known; the people connected are told when it changes.</summary>
    public VideoFormats ScreenDecodes
    {
        get => (VideoFormats)Volatile.Read(ref _screenDecodes);
        set
        {
            if (Interlocked.Exchange(ref _screenDecodes, (int)value) == (int)value) return;
            foreach (var peer in _peers.Values) Send(peer.Connection, new Wire { Type = Wire.Caps, Dec = (int)value });
        }
    }

    private void NoteDecodes(PeerId peer, int? said) => _peerDecodes[peer] = (VideoFormats)(said ?? 0) & VideoFormats.All;

    // What everyone watching a stream we share, or asking to, can play. Everything when nobody is.
    internal VideoFormats ViewersDecode(MediaGroup g)
    {
        long now = Environment.TickCount64;
        List<PeerId> viewers;
        lock (g.Gate) viewers = g.Map.Keys.Concat(g.Children.Keys).Concat(g.JoinAsked.Where(kv => now - kv.Value.Last <= 30_000).Select(kv => kv.Key)).ToList();
        var all = VideoFormats.All;
        foreach (var viewer in viewers) all &= _peerDecodes.GetValueOrDefault(viewer);
        return all;
    }
}
