namespace Yaparr.Screen;

/// <summary>
/// Which pictures of a screen that does not change are left out. The first two seconds of repeats are sent, since the encoder uses them to sharpen the picture (a page of
/// text goes from rough to clean in that time) until there is nothing left to gain; after that they only cost data, and one a second is enough to show that the share is
/// there and to mend what was lost. The first picture that differs is sent at once. A key frame begins it again: it is a new, rougher picture. Pure: the clock is passed in.
/// </summary>
public sealed class StillRest
{
    /// <summary>How long repeats are still sent after the picture last changed, or after a key frame.</summary>
    public const long SettleMs = 2000;

    /// <summary>How many repeats are sent at least, however long that takes: the encoder sharpens a little with each, so a share of few pictures a second needs longer.</summary>
    public const int SettlePictures = 120;

    /// <summary>How often one is sent after that. Viewers take a picture that stops for 2.5 seconds for an interruption, so one may be lost.</summary>
    public const long EveryMs = 1000;

    private long _changedAt = long.MinValue / 2, _keyAt = long.MinValue / 2, _sentAt = long.MinValue / 2;
    private int _sent;

    /// <summary>Whether the picture in hand can be left out. <paramref name="keyAtMs"/> is when the last key frame was made; all times are of one millisecond clock.</summary>
    public bool CanLeaveOut(bool changed, long nowMs, long keyAtMs)
    {
        if (changed) _changedAt = nowMs;
        if (changed || keyAtMs != _keyAt) _sent = 0;
        _keyAt = keyAtMs;
        if (_sent >= SettlePictures && nowMs - Math.Max(_changedAt, keyAtMs) >= SettleMs && nowMs - _sentAt < EveryMs) return true;
        _sentAt = nowMs;
        _sent++;
        return false;
    }
}
