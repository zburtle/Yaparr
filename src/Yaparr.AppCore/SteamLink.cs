using System.Text.RegularExpressions;
using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>
/// The <c>steam://</c> links that may be clicked in a message: joining a lobby, connecting to a game server, starting a game and opening its store page. Anything else
/// (<c>steam://run/620//-args</c> with arguments, <c>steam://install</c>, <c>steam://openurl</c>, a browser-run URL, ...) is left as plain text, since the link is
/// the sender's words and Steam would act on all of them.
/// </summary>
public static partial class SteamLink
{
    public enum Kind { JoinLobby, Connect, Run, Store }

    private const int MaxLength = 200;

    [GeneratedRegex(@"steam://(?:joinlobby/\d{1,10}/\d{1,20}/\d{1,20}|connect/[A-Za-z0-9.\-]{1,100}(?::\d{1,5})?(?:/[A-Za-z0-9_\-]{1,64})?|run/\d{1,10}|store/\d{1,10})(?![\w/:?#%])", RegexOptions.IgnoreCase)]
    private static partial Regex Pattern();

    /// <summary>What the link does, or null when it is not one of the allowed forms (the whole text has to be exactly one).</summary>
    public static Kind? Classify(string url)
    {
        var m = Pattern().Match(url);
        if (!m.Success || m.Index != 0 || m.Length != url.Length || url.Length > MaxLength) return null;
        var path = url["steam://".Length..];
        return path.Split('/')[0].ToLowerInvariant() switch
        {
            "joinlobby" => Kind.JoinLobby,
            "connect" => Kind.Connect,
            "run" => Kind.Run,
            "store" => Kind.Store,
            _ => null,
        };
    }

    /// <summary>The allowed links in some words, where each starts and how long it is, in the same shape as the web links so the apps can draw and click both.</summary>
    public static IReadOnlyList<LinkPreview.Span> In(string text)
    {
        var found = new List<LinkPreview.Span>();
        foreach (Match m in Pattern().Matches(text))
            if (m.Length <= MaxLength && Classify(m.Value) != null) found.Add(new LinkPreview.Span(m.Index, m.Length, m.Value));
        return found;
    }

    /// <summary>The app id the link is for (a lobby's game, a game to start or show); null for a server address.</summary>
    public static long? AppId(string url) =>
        Classify(url) is Kind.JoinLobby or Kind.Run or Kind.Store && long.TryParse(url["steam://".Length..].Split('/')[1], out var id) ? id : null;

    /// <summary>What to ask before opening it: what Steam will do, in words, naming the game when it is installed here.</summary>
    public static string Describe(string url, Func<long, string?>? nameOf = null)
    {
        var kind = Classify(url);
        if (kind == null) return "";
        var game = AppId(url) is { } id ? nameOf?.Invoke(id) ?? $"Steam game {id}" : null;
        var parts = url["steam://".Length..].Split('/');
        return kind switch
        {
            Kind.JoinLobby => $"Steam will open and join a lobby for {game}.",
            Kind.Run => $"Steam will open and start {game}.",
            Kind.Store => $"Steam will open the store page of {game}.",
            _ => $"Steam will open and connect to the game server at {parts[1]}.",
        };
    }
}
