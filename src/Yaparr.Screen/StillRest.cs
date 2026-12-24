namespace Yaparr.Screen;

/// <summary>
/// Which pictures of a screen that does not change are left out. The first second of repeats is sent, since the encoder uses them to sharpen the picture (a page of
/// text goes from rough to clean in that time); after that they only cost data, and one a second is enough to show that the share is there and to mend what was lost.
/// The first picture that differs is sent at once. A key frame begins the second again: it is a new, rougher picture. Pure: the clock is passed in.
/// </summary>
public sealed class StillRest
{
    /// <summary>How long repeats are still sent after the picture last changed, or after a key frame.</summary>
    public const long SettleMs = 1000;

    /// <summary>How often one is sent after that. Viewers take a picture that stops for 2.5 seconds for an interruption, so one may be lost.</summary>
    public const long EveryMs = 1000;

    private long _changedAt = long.MinValue / 2, _sentAt = long.MinValue / 2;

    /// <summary>Whether the picture in hand can be left out. <paramref name="keyAtMs"/> is when the last key frame was made; all times are of one millisecond clock.</summary>
    public bool CanLeaveOut(bool changed, long nowMs, long keyAtMs)
    {
        if (changed) _changedAt = nowMs;
        if (nowMs - Math.Max(_changedAt, keyAtMs) >= SettleMs && nowMs - _sentAt < EveryMs) return true;
        _sentAt = nowMs;
        return false;
    }
}
