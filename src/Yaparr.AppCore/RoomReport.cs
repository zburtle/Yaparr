using System.Globalization;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.AppCore;

/// <summary>
/// Reporting a message to the people who run the room: its owner and admins, who can delete it or ban its author. Yaparr has no moderator of its
/// own (messages never reach a server), so a report is an ordinary direct message to each of them, which the reporter can read in their own chats
/// and every version of Yaparr can show.
/// </summary>
public static class RoomReport
{
    /// <summary>The longest part of the reported words that is quoted.</summary>
    public const int MaxQuote = 1000;

    /// <summary>The longest reason the reporter can give.</summary>
    public const int MaxReason = 500;

    /// <summary>Who a report about this account goes to: the owner and the admins, without you, the person reported and anyone you blocked.</summary>
    public static IReadOnlyList<PeerId> Recipients(ChatNode node, ChatRoom room, PeerId about)
    {
        if (room.Owner is not { } owner) return Array.Empty<PeerId>();
        return room.Admins.Prepend(owner).Distinct()
            .Where(p => p != about && p != node.AccountId && !node.IsMyDevice(p) && !node.IsBlocked(p) && !room.IsBanned(p))
            .ToList();
    }

    /// <summary>Whether this message can be reported: someone else's, in a room you are not banned from that has somebody to tell.</summary>
    public static bool CanReport(ChatNode node, ChatRoom room, ChatMessage message) =>
        !node.IsMyDevice(message.From.Id) && message.From.Account != node.AccountId && !room.IsBanned(node.AccountId)
        && Recipients(node, room, message.From.Account).Count > 0;

    /// <summary>The words of the report.</summary>
    public static string Text(ChatRoom room, ChatMessage message, string reason)
    {
        var channel = room.Channels.FirstOrDefault(c => c.Id == (message.Channel ?? RoomChannels.DefaultText))?.Name;
        var when = message.Timestamp.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);
        var words = message.Parts.Body.Trim();
        if (words.Length > MaxQuote) words = words[..(char.IsHighSurrogate(words[MaxQuote - 1]) ? MaxQuote - 1 : MaxQuote)] + "…";
        if (message.Attachment != null) words = ("[a picture] " + words).TrimEnd();
        else if (message.File != null) words = ("[a file] " + words).TrimEnd();
        reason = reason.Trim();
        if (reason.Length > MaxReason) reason = reason[..(char.IsHighSurrogate(reason[MaxReason - 1]) ? MaxReason - 1 : MaxReason)];

        var lines = new List<string>
        {
            $"⚑ Report from the room \"{room.Name}\"",
            $"About: {message.From.DisplayName} ({message.From.Account.Short})",
            $"Where: {(channel == null ? "" : "#" + channel + ", ")}{when}",
        };
        if (reason.Length > 0) lines.Add("Reason: " + reason);
        lines.Add("Their message:");
        lines.Add(words);
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Sends the report. Someone you have never been connected to can only be told while they are connected; those are counted as
    /// <see cref="ReportResult.Unreached"/>.
    /// </summary>
    public static async Task<ReportResult> SendAsync(ChatNode node, ChatRoom room, ChatMessage message, string reason)
    {
        var text = Text(room, message, reason);
        var sent = new List<(PeerId, string)>();
        int unreached = 0;
        foreach (var person in Recipients(node, room, message.From.Account))
        {
            try { sent.Add((person, await node.GetDirectChat(person).SendAsync(text))); }
            catch (InvalidOperationException) { unreached++; }
        }
        return new ReportResult(text, sent, unreached);
    }
}

/// <summary>What became of a report: the words, the direct message to each person it went to, and how many could not be reached.</summary>
public sealed record ReportResult(string Text, IReadOnlyList<(PeerId To, string MessageId)> Sent, int Unreached)
{
    /// <summary>What to tell the person who reported. Short, so it fits the line under a room's name on a phone.</summary>
    public string Notice => Sent.Count == 0 ? "Couldn't reach anyone who runs this room"
        : $"Report sent to {(Sent.Count == 1 ? "1 person" : Sent.Count + " people")}" + (Unreached > 0 ? $", {Unreached} not reached" : " as a message");
}
