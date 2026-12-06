using System.Text;

namespace Yaparr.AppCore;

/// <summary>How a piece of a message is drawn.</summary>
[Flags]
public enum TextStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Strike = 4,
    /// <summary>Written between backticks, or inside a fenced block: shown as it is, with no other formatting and no links.</summary>
    Code = 8,
    /// <summary>A line that began with "&gt; ".</summary>
    Quote = 16,
    /// <summary>With <see cref="Code"/>: a fenced block, not a few words.</summary>
    Block = 32,
}

/// <summary>A piece of a message with one look. <see cref="Spoiler"/> is 0, or the number (from 1) of the <c>||spoiler||</c> it is in, which is hidden until it is clicked.</summary>
public readonly record struct FormattedRun(string Text, TextStyle Style, int Spoiler = 0)
{
    public bool IsCode => (Style & TextStyle.Code) != 0;
}

/// <summary>
/// The small Markdown subset of messages: <c>**bold**</c>, <c>*italic*</c>, <c>***both***</c>, <c>~~strike~~</c>, <c>`code`</c>,
/// fenced code blocks, <c>||spoiler||</c> and <c>&gt; quote</c> lines. The words go over the wire exactly as typed; only the receiving
/// app reads them like this, so an older app just shows the characters. Marks that are not closed, or have nothing (or only a space
/// at the edge) inside, stay as typed. No HTML, no images, no links of its own.
/// </summary>
public static class MessageFormat
{
    private const string Marks = "*~|`>";

    /// <summary>Cuts the words into pieces with one look each. The pieces put together are the words without the marks that formatted them.</summary>
    public static IReadOnlyList<FormattedRun> Parse(string? text)
    {
        text ??= "";
        if (text.AsSpan().IndexOfAny(Marks) < 0) return new[] { new FormattedRun(text, TextStyle.None) };

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var runs = new List<FormattedRun>();
        int spoilers = 0;
        bool previousQuote = false, first = true;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            bool quote = false;
            if (line.StartsWith("```"))
            {
                int close = -1;
                for (int k = i + 1; k < lines.Length; k++)
                    if (lines[k].TrimEnd() == "```") { close = k; break; }
                if (close >= 0)
                {
                    if (!first) runs.Add(new FormattedRun("\n", TextStyle.None));
                    first = false;
                    // What follows the opening fence on its line (a language name) is not shown.
                    runs.Add(new FormattedRun(string.Join("\n", lines[(i + 1)..close]), TextStyle.Code | TextStyle.Block));
                    i = close;
                    previousQuote = false;
                    continue;
                }
            }
            if (line.StartsWith("> ")) { quote = true; line = line[2..]; }
            if (!first) runs.Add(new FormattedRun("\n", quote && previousQuote ? TextStyle.Quote : TextStyle.None));
            first = false;
            Inline(line, quote ? TextStyle.Quote : TextStyle.None, 0, runs, ref spoilers);
            previousQuote = quote;
        }
        return Merge(runs);
    }

    /// <summary>The words as plain text for a one-line preview (a reply bar, the chat list): no marks, and a spoiler is not given away.</summary>
    public static string Plain(string? text)
    {
        var sb = new StringBuilder();
        int last = 0;
        foreach (var run in Parse(text))
        {
            if (run.Spoiler == 0) sb.Append(run.Text);
            else if (run.Spoiler != last) sb.Append("[spoiler]");
            last = run.Spoiler;
        }
        return sb.ToString();
    }

    private static void Inline(string s, TextStyle style, int spoiler, List<FormattedRun> runs, ref int spoilers)
    {
        var plain = new StringBuilder();
        void Flush() { if (plain.Length > 0) { runs.Add(new FormattedRun(plain.ToString(), style, spoiler)); plain.Clear(); } }
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '`')
            {
                int j = s.IndexOf('`', i + 1);
                if (j > i + 1)
                {
                    Flush();
                    runs.Add(new FormattedRun(s[(i + 1)..j], style | TextStyle.Code, spoiler));
                    i = j + 1;
                    continue;
                }
            }
            else if (c is '*' or '~' or '|')
            {
                int n = 1;
                while (i + n < s.Length && s[i + n] == c) n++;
                bool allowed = c == '*' ? n <= 3 : n == 2;
                int close = allowed ? FindClose(s, c, n, i + n) : -1;
                // Bold, italic and strike need a character, not a space, next to the marks; a spoiler may have any words.
                if (close >= 0 && (c == '|' || (!char.IsWhiteSpace(s[i + n]) && !char.IsWhiteSpace(s[close - 1]))))
                {
                    Flush();
                    var inner = s[(i + n)..close];
                    if (c == '|')
                    {
                        int id = ++spoilers;
                        Inline(inner, style, id, runs, ref spoilers);
                    }
                    else
                    {
                        var add = c == '~' ? TextStyle.Strike : n == 1 ? TextStyle.Italic : n == 2 ? TextStyle.Bold : TextStyle.Bold | TextStyle.Italic;
                        Inline(inner, style | add, spoiler, runs, ref spoilers);
                    }
                    i = close + n;
                    continue;
                }
                plain.Append(c, n);
                i += n;
                continue;
            }
            plain.Append(c);
            i++;
        }
        Flush();
    }

    // The start of the next run of exactly n of c at or after from (a longer or shorter run is another mark), or -1.
    private static int FindClose(string s, char c, int n, int from)
    {
        int i = from;
        while (i < s.Length)
        {
            if (s[i] != c) { i++; continue; }
            int len = 1;
            while (i + len < s.Length && s[i + len] == c) len++;
            if (len == n && i > from) return i;
            i += len;
        }
        return -1;
    }

    private static List<FormattedRun> Merge(List<FormattedRun> runs)
    {
        var merged = new List<FormattedRun>();
        foreach (var run in runs)
        {
            if (run.Text.Length == 0 && !(run.Style.HasFlag(TextStyle.Block))) continue;
            if (merged.Count > 0 && merged[^1].Style == run.Style && merged[^1].Spoiler == run.Spoiler && !run.Style.HasFlag(TextStyle.Block))
                merged[^1] = merged[^1] with { Text = merged[^1].Text + run.Text };
            else merged.Add(run);
        }
        if (merged.Count == 0) merged.Add(new FormattedRun("", TextStyle.None));
        return merged;
    }
}
