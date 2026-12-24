namespace Yaparr.Screen;

/// <summary>
/// Whether what is shared is moving or all but still, from which of its pictures differ from the one before. A caret that blinks or someone typing changes a few
/// pictures a second and counts as still; a film, a game or scrolling changes most of them.
/// </summary>
public sealed class MotionMeter
{
    private const int WindowMs = 2000;

    /// <summary>More changed pictures than this in the window is moving (ten a second).</summary>
    public const int MovingChanges = 20;

    private readonly Queue<long> _changes = new();

    /// <summary>Counts the picture in hand and says whether the screen is moving. <paramref name="nowMs"/> is a millisecond clock.</summary>
    public bool Note(bool changed, long nowMs)
    {
        if (changed) _changes.Enqueue(nowMs);
        while (_changes.Count > 0 && nowMs - _changes.Peek() >= WindowMs) _changes.Dequeue();
        return _changes.Count > MovingChanges;
    }
}
