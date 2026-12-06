namespace Yaparr.Chat;

/// <summary>
/// Messages that disappear after a timer. The timer is written into the message's envelope (<see cref="MessageEnvelope.Wrap"/>), so the author's signature covers it: a message
/// expires at its signed time plus the timer, and nobody can lengthen, shorten or add a timer on someone else's message. An honest device drops an expired message wherever it
/// comes from (live, catch-up, a back request, a mailbox, a backup) and removes it for good (<see cref="IChatHistoryStore.ApplyRemoved"/>, the same record as a moderator's removal),
/// so it is not kept or served again. This is cooperative only: a modified client, or a screenshot, can keep a message.
/// </summary>
public static class Disappearing
{
    /// <summary>The timers a message can have: 1 hour, 1 day, 1 week.</summary>
    public static readonly IReadOnlyList<TimeSpan> Timers = new[] { TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(7) };

    public static bool IsAllowed(TimeSpan span) => Timers.Contains(span);

    /// <summary>The words for a timer in the apps: "Off", "1 hour", "1 day" or "1 week".</summary>
    public static string Name(TimeSpan? span) => span == null ? "Off" : span.Value.TotalDays >= 7 ? "1 week" : span.Value.TotalDays >= 1 ? "1 day" : "1 hour";

    /// <summary>The same in short ("1h", "1d", "1w") for a small button.</summary>
    public static string Short(TimeSpan span) => span.TotalDays >= 7 ? "1w" : span.TotalDays >= 1 ? "1d" : "1h";

    /// <summary>What a message with this timer says about itself. It says "disappearing", never "deleted for everyone": a changed app or a screenshot can keep it.</summary>
    public static string Describe(TimeSpan span) => "disappears after " + Name(span);

    /// <summary>The choice after this one when a button is pressed: off, 1 hour, 1 day, 1 week, off again.</summary>
    public static TimeSpan? Next(TimeSpan? now)
    {
        if (now == null) return Timers[0];
        int i = Timers.ToList().IndexOf(now.Value);
        return i >= 0 && i + 1 < Timers.Count ? Timers[i + 1] : null;
    }

    /// <summary>The timer for a number of seconds read from a header, or null when it is not one of <see cref="Timers"/>.</summary>
    /// <summary>The timer a message text carries, wherever it is written: in the envelope header of words, or in the description of a picture, GIF or file. Reactions and edits carry none.</summary>
    internal static TimeSpan? TimerOf(string text)
    {
        if (!MayHaveTimer(text) || MessageEnvelope.AnnotationTarget(text) != null) return null;
        if (Attachment.TryParse(text, out var picture, out _)) return picture.DisappearAfter;
        if (Yaparr.Chat.Files.FileOffer.TryParse(text, out var offer, out _)) return offer.DisappearAfter;
        return MessageEnvelope.Parse(text).DisappearAfter;
    }

    internal static TimeSpan? FromSeconds(int? seconds) =>
        seconds is { } s && Timers.FirstOrDefault(t => (int)t.TotalSeconds == s) is { } t && t != default ? t : null;

    // The header is JSON in the first part of the text; this tells cheaply that a message may carry a timer before the header is read.
    internal static bool MayHaveTimer(string text) => text.Length > 0 && text[0] == '\u0001' && text.Contains("\"d\":", StringComparison.Ordinal);

    /// <summary>When the message disappears (unix milliseconds), or null when it has no timer. Reactions never carry one.</summary>
    public static long? ExpiresAt(StoredMessage m)
    {
        return TimerOf(m.Text) is { } after ? m.Ts + (long)after.TotalMilliseconds : null;
    }

    public static bool IsExpired(StoredMessage m, long nowMs) => ExpiresAt(m) is { } at && at <= nowMs;

    /// <summary>The same for a direct message: counted from the time its author signed (<see cref="DirectRecord.St"/>), or the time kept for one from before that was recorded.</summary>
    public static long? ExpiresAt(DirectRecord r)
    {
        return TimerOf(r.Text) is { } after ? (r.St > 0 ? r.St : r.Ts) + (long)after.TotalMilliseconds : null;
    }

    public static bool IsExpired(DirectRecord r, long nowMs) => ExpiresAt(r) is { } at && at <= nowMs;

    public static bool IsExpired(DirectRecord r) => IsExpired(r, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public static bool IsExpired(StoredMessage m) => IsExpired(m, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
}
