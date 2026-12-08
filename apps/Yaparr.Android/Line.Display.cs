using Avalonia;

namespace Yaparr.AndroidApp;

// How a message sits among the others: the sender shown once for a run of messages, the "New messages" line, and long messages folded.
public sealed partial class Line
{
    /// <summary>How far apart two messages of one person can be and still be shown as one run (the same as on the computer).</summary>
    public static readonly TimeSpan RunGap = TimeSpan.FromMinutes(5);

    /// <summary>Whether <paramref name="next"/> goes on the run of <paramref name="previous"/>: the same sender, close in time.</summary>
    public static bool Continues(Line previous, Line next) =>
        !previous.IsMarker && !next.IsMarker && previous.Mine == next.Mine
        && (previous.Account ?? previous.Who) == (next.Account ?? next.Who)
        && next.When >= previous.When && next.When - previous.When <= RunGap;

    private bool _continuesRun, _showNewLine, _expanded;

    /// <summary>True when the same person sent the message just before, a few minutes earlier at most: their name and picture are not shown again (kept up to date by <see cref="Chat"/>).</summary>
    public bool ContinuesRun
    {
        get => _continuesRun;
        set { if (_continuesRun == value) return; _continuesRun = value; Raise(); Raise(nameof(ShowSender)); Raise(nameof(RunMargin)); }
    }

    /// <summary>The name and picture above a message from someone else, left out when it goes on their run.</summary>
    public bool ShowSender => !Mine && !_continuesRun;

    /// <summary>The messages of one run sit closer together.</summary>
    public Thickness RunMargin => _continuesRun ? new Thickness(0, -6, 0, 0) : default;

    /// <summary>True for the first message that was unread when the chat was opened: a "New messages" line goes above it.</summary>
    public bool ShowNewLine
    {
        get => _showNewLine;
        set { if (_showNewLine == value) return; _showNewLine = value; Raise(); }
    }

    /// <summary>A message with more lines or characters than this is folded, with "Show more" under it.</summary>
    public const int FoldLines = 15, FoldChars = 1500;

    /// <summary>Long enough to be folded.</summary>
    public bool IsLong => HasPlainText && (Text.Length > FoldChars || Text.AsSpan().Count('\n') >= FoldLines);

    /// <summary>A long message the person opened out with "Show more".</summary>
    public bool Expanded
    {
        get => _expanded;
        set { if (_expanded == value) return; _expanded = value; Raise(); RaiseFold(); }
    }

    /// <summary>The lines shown of the words: all of them, or the first few of a long message that is folded.</summary>
    public int BodyMaxLines => IsLong && !_expanded ? FoldLines : 0;

    public string ShowMoreText => _expanded ? "Show less" : "Show more";

    private void RaiseFold()
    {
        Raise(nameof(IsLong));
        Raise(nameof(BodyMaxLines));
        Raise(nameof(ShowMoreText));
    }
}
