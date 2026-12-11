using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yaparr.Chat;

/// <summary>
/// A friend request, the answer to one, or that someone took you off their list, sent to one person in a direct chat. It travels behind a marker in the text of the message, like a room invitation, so it is
/// signed and encrypted like any message and an older version just shows it as text. Only a direct chat is taken as one: the same text in a room is plain words.
/// Receiving a request asks for nothing and adds nobody; the person decides (see <c>Yaparr.AppCore.Friends</c>).
/// </summary>
public sealed record FriendMessage(FriendMessageKind Kind)
{
    private const string Marker = "\u0001yaparr-friend1\u0001";

    /// <summary>The message text that carries this.</summary>
    public string ToText() => Marker + JsonSerializer.Serialize(new Dto { T = Kind switch { FriendMessageKind.Ask => "ask", FriendMessageKind.Accept => "yes", _ => "no" } }, Json);

    /// <summary>Recognises a message that asks to be friends or accepts. Anything malformed or of a kind this version does not know is treated as plain text.</summary>
    public static bool TryParse(string? text, out FriendMessage message)
    {
        message = null!;
        if (text == null || !text.StartsWith(Marker, StringComparison.Ordinal) || text.Length > Marker.Length + 64) return false;
        try
        {
            var kind = JsonSerializer.Deserialize<Dto>(text.AsSpan(Marker.Length), Json)?.T switch
            {
                "ask" => FriendMessageKind.Ask,
                "yes" => FriendMessageKind.Accept,
                "no" => FriendMessageKind.Remove,
                _ => (FriendMessageKind?)null,
            };
            if (kind == null) return false;
            message = new FriendMessage(kind.Value);
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed class Dto
    {
        public string? T { get; set; }
    }
}

public enum FriendMessageKind
{
    /// <summary>"I would like us to be friends."</summary>
    Ask,
    /// <summary>"Yes": the answer to a request.</summary>
    Accept,
    /// <summary>"Not any more": they took you off their list, or withdrew a request. The apps do not show it or announce it; it only updates the list.</summary>
    Remove,
}
