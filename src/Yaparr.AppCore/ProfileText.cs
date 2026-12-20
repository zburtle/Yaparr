using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>How a custom status and a profile are written in the apps (one line for a status, a summary of your own profile), so every screen says them the same way.</summary>
public static class ProfileText
{
    /// <summary>"🌴 On holiday · Do Not Disturb": the emoji and text, then Do Not Disturb when it is on; empty for a status that says nothing.</summary>
    public static string StatusLine(UserStatus status)
    {
        var parts = new List<string>(2);
        var words = (status.Emoji + " " + status.Text).Trim();
        if (words.Length > 0) parts.Add(words);
        if (status.Dnd) parts.Add("Do Not Disturb");
        return string.Join(" · ", parts);
    }

    /// <summary>What the profile header says of your own bio, links and status; a line saying nothing is shared when all are empty.</summary>
    public static string Summary(UserStatus status, UserProfile profile)
    {
        var lines = new List<string>(3);
        var s = StatusLine(status);
        if (s.Length > 0) lines.Add(s);
        if (profile.Bio.Length > 0) lines.Add(profile.Bio);
        if (profile.Links.Count > 0) lines.Add(string.Join("  ", profile.Links));
        return lines.Count == 0 ? "Nothing shared. Everything here is optional." : string.Join("\n", lines);
    }

    /// <summary>The links typed one to a box (or one to a line): blanks dropped, each trimmed. A link with no scheme gets https://, since people type "example.org".</summary>
    public static string[] ParseLinks(IEnumerable<string?> typed) =>
        typed.Select(t => (t ?? "").Trim()).Where(t => t.Length > 0)
            .Select(t => t.Contains("://", StringComparison.Ordinal) ? t : "https://" + t).ToArray();
}
