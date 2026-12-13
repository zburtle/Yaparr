using Yaparr.Chat;

namespace Yaparr.Screen;

/// <summary>
/// Keeps a share to what its viewers can play (see <see cref="VideoFormats"/>): leaves the other formats out of what is tried, and says when the
/// encoder has to be started again because that changed.
/// </summary>
internal sealed class ViewerFormats
{
    /// <summary>How long a left-out format must have been playable by everyone before the share goes back to it.</summary>
    internal const long ReturnAfterMs = 30_000;

    private int _leftOut;
    private long _playableSince = -1;

    /// <summary>The formats the last plan left out for the sake of a viewer.</summary>
    public VideoFormats LeftOut => (VideoFormats)Volatile.Read(ref _leftOut);

    /// <summary>Says which formats were left out and why, or null when none were.</summary>
    public string? Note => LeftOut switch
    {
        VideoFormats.None => null,
        VideoFormats.H265 => Say("H.265"),
        VideoFormats.Av1 => Say("AV1"),
        _ => Say("H.265 and AV1"),
    };

    private static string Say(string what) => $"{what} left out: someone watching can't play it, or has an older Yaparr";

    private static VideoFormats FormatOf(ScreenCodec codec) => codec switch { ScreenCodec.H265 => VideoFormats.H265, ScreenCodec.Av1 => VideoFormats.Av1, _ => VideoFormats.None };

    private static bool Plays(VideoFormats viewers, ScreenCodec codec) => (viewers & FormatOf(codec)) == FormatOf(codec);

    /// <summary>What of <paramref name="plan"/> every viewer can play. H.264 and VP8 always stay.</summary>
    public List<(ScreenCodec Codec, HardwareEncoder? Encoder)> Filter(List<(ScreenCodec Codec, HardwareEncoder? Encoder)> plan, VideoFormats viewers)
    {
        var leftOut = VideoFormats.None;
        foreach (var (codec, _) in plan)
            if (!Plays(viewers, codec)) leftOut |= FormatOf(codec);
        Volatile.Write(ref _leftOut, (int)leftOut);
        _playableSince = -1;
        return plan.Where(p => Plays(viewers, p.Codec)).ToList();
    }

    /// <summary>
    /// Whether the encoder should be started again: at once when a viewer cannot play the codec in use, and after <see cref="ReturnAfterMs"/> when a
    /// format that was left out can be played by all again.
    /// </summary>
    public bool ShouldRestart(ScreenCodec inUse, VideoFormats viewers, long nowMs)
    {
        if (!Plays(viewers, inUse)) return true;
        if ((LeftOut & viewers) == VideoFormats.None) { _playableSince = -1; return false; }
        if (_playableSince < 0) _playableSince = nowMs;
        return nowMs - _playableSince >= ReturnAfterMs;
    }
}
