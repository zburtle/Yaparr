namespace Yaparr.AppCore;

/// <summary>The words for who is typing, shown where a conversation is listed.</summary>
public static class TypingText
{
    /// <summary>"Ann is typing…", "Ann and Bo are typing…", "Ann, Bo and Cy are typing…" or "Several people are typing…" (more than three); empty when nobody is.</summary>
    public static string For(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0] + " is typing…",
        2 => names[0] + " and " + names[1] + " are typing…",
        3 => names[0] + ", " + names[1] + " and " + names[2] + " are typing…",
        _ => "Several people are typing…",
    };
}
