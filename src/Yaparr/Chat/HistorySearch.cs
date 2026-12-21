using System.Globalization;
using System.Text;

namespace Yaparr.Chat;

/// <summary>
/// What a person typed in a search box, split into the words to look for and the filters: <c>from:name</c> (the author's name, or the start of
/// their account id), <c>in:name</c> (a room or chat, resolved by the app, which knows the names), <c>after:2026-01-31</c> and <c>before:2026-02-28</c>
/// (UTC days; <c>after</c> includes its day, <c>before</c> does not). A filter with an empty value, or a date that is not one, is just words.
/// Words in quotes (<c>"two words"</c>) are looked for as a phrase, and a word being typed matches by its start (<c>pic</c> finds "picture").
/// </summary>
public sealed record SearchQuery(string Text, string? From = null, string? In = null, long? After = null, long? Before = null)
{
    /// <summary>True when there is nothing to look for: no words and no filter.</summary>
    public bool IsEmpty => Text.Length == 0 && From == null && In == null && After == null && Before == null;

    public static SearchQuery Parse(string input)
    {
        string? from = null, @in = null;
        long? after = null, before = null;
        var words = new List<string>();
        foreach (var token in Tokens(input))
        {
            int colon = token.IndexOf(':');
            if (colon > 0 && !token.StartsWith('"'))
            {
                var name = token[..colon].ToLowerInvariant();
                var value = token[(colon + 1)..].Trim('"');
                if (value.Length > 0)
                {
                    if (name == "from") { from = value; continue; }
                    if (name == "in") { @in = value; continue; }
                    if (name is "after" or "before" && DateTimeOffset.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day))
                    {
                        if (name == "after") after = day.ToUnixTimeMilliseconds(); else before = day.ToUnixTimeMilliseconds();
                        continue;
                    }
                }
            }
            words.Add(token);
        }
        return new SearchQuery(string.Join(' ', words), from, @in, after, before);
    }

    // Splits on spaces, keeping a quoted run (also after "from:") in one token with its quotes.
    private static IEnumerable<string> Tokens(string input)
    {
        var current = new StringBuilder();
        bool quoted = false;
        foreach (var c in input)
        {
            if (c == '"') { quoted = !quoted; current.Append(c); }
            else if (char.IsWhiteSpace(c) && !quoted) { if (current.Length > 0) { yield return current.ToString(); current.Clear(); } }
            else current.Append(c);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    /// <summary>
    /// The words as the terms of a full-text match: each word, or quoted phrase, in quotes (so nothing a person types can be taken for search syntax), the last word by its start
    /// unless it is a phrase. Null when there is no word to look for.
    /// </summary>
    public string? MatchExpression()
    {
        var terms = new List<(string Text, bool Phrase)>();
        foreach (var token in Tokens(Text))
        {
            bool phrase = token.Length > 1 && token[0] == '"' && token[^1] == '"';
            var text = token.Replace("\"", "");
            // Something with no letter or digit has nothing to be found by.
            if (text.Any(char.IsLetterOrDigit)) terms.Add((text, phrase));
        }
        if (terms.Count == 0) return null;
        return string.Join(' ', terms.Select((t, i) => "\"" + t.Text + "\"" + (i == terms.Count - 1 && !t.Phrase ? "*" : "")));
    }
}

/// <param name="Query">What to look for.</param>
/// <param name="Scope">Limits the search to one room (its key) or one chat (<c>d:</c> and the person's account), or null for all of them.</param>
/// <param name="Channel">With a room, limits it to one text channel (null is every channel; the first channel is <see cref="RoomChannels.DefaultText"/> or empty).</param>
public sealed record SearchRequest(SearchQuery Query, string? Scope = null, string? Channel = null, int Limit = 50, int Skip = 0);

/// <summary>
/// One message found. <see cref="Scope"/>, <see cref="Channel"/> and <see cref="Key"/> are where it is, to open it (<see cref="IsDirect"/> says a chat rather than a room).
/// <see cref="Snippet"/> is a piece of the words around the match, in which what matched is between <see cref="MatchStart"/> and <see cref="MatchEnd"/>.
/// </summary>
public sealed record SearchHit(string Scope, string? Channel, string Key, string From, string Name, long Ts, string Text, string Snippet)
{
    public const char MatchStart = '\u0002', MatchEnd = '\u0003';

    public bool IsDirect => Scope.StartsWith(DirectRemovals.Prefix, StringComparison.Ordinal);

    /// <summary>The account of the other person, for a hit in a chat.</summary>
    public string? Peer => IsDirect ? Scope[DirectRemovals.Prefix.Length..] : null;
}

/// <summary>
/// A history that can be searched. The search only ever finds what the history holds: a message that is removed, edited, or that has expired is
/// not found, and a message this device never fetched cannot be. <see cref="Text"/> is what a person wrote, without what travels with it
/// (a reply's header, a picture, a reaction, a room's start record).
/// </summary>
public interface ISearchableHistory
{
    /// <summary>The messages (newest first) that have all the words, and satisfy the filters. A request with nothing in it finds nothing.</summary>
    IReadOnlyList<SearchHit> Search(SearchRequest request);

    /// <summary>
    /// Takes these messages of a room or chat (<see cref="SearchHit.Scope"/>) out of the search without waiting for them to be removed from the history.
    /// The SQLite store follows its own removals and edits by itself, so this is for a store that keeps a message hidden rather than deleted (a disappearing message,
    /// an author's delete that is kept as a note). Returns how many were in the search.
    /// </summary>
    int PurgeFromSearch(string scope, IReadOnlyCollection<string> keys);

    /// <summary>Makes the search from the history again (after anything that changed messages behind the store's back).</summary>
    void RebuildSearch();
}

/// <summary>The words of a message, as they are searched.</summary>
public static class SearchText
{
    /// <summary>
    /// What a person wrote in the text of a message (with a reply's header taken off); empty for what has nothing to find: a reaction, a room's start record,
    /// or anything else that travels in the text behind a marker (a file, a picture).
    /// </summary>
    public static string Of(string text)
    {
        if (text.Length == 0 || MessageEnvelope.IsReactionText(text) || MessageEnvelope.IsEditText(text) || MessageEnvelope.IsMoveText(text) || MessageEnvelope.IsStartText(text)) return "";
        var body = MessageEnvelope.Parse(text).Body;
        return body.Length == 0 || body[0] == '\u0001' ? "" : body;
    }
}
