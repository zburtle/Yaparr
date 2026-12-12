using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yaparr.Chat;

/// <summary>
/// The end of a call that was rung for with a <see cref="RoomInvite"/> that has <see cref="RoomInvite.Call"/> set: the person called said no (<see cref="CallMessageKind.Decline"/>), or
/// the caller gave up before anyone answered (<see cref="CallMessageKind.Cancel"/>), or the person called answered (<see cref="CallMessageKind.Answer"/>, which stops the ringing on their other devices). It names the call by the id of its room (<see cref="RoomKey.RoomId"/>). It travels behind a marker in the text of a
/// message in a direct chat, like a room invitation, so it is signed and encrypted like any message; the apps neither show it nor announce it, it only stops the ringing. Only a direct
/// chat is taken as one: the same text in a room is plain words.
/// </summary>
public sealed record CallMessage(CallMessageKind Kind, string RoomId)
{
    private const string Marker = "\u0001yaparr-call1\u0001";

    public string ToText() => Marker + JsonSerializer.Serialize(new Dto { T = Kind switch { CallMessageKind.Decline => "no", CallMessageKind.Answer => "yes", _ => "end" }, R = RoomId }, Json);

    /// <summary>Recognises one of these. Anything malformed, or of a kind this version does not know, is treated as plain text.</summary>
    public static bool TryParse(string? text, out CallMessage message)
    {
        message = null!;
        if (text == null || !text.StartsWith(Marker, StringComparison.Ordinal) || text.Length > Marker.Length + 200) return false;
        try
        {
            var dto = JsonSerializer.Deserialize<Dto>(text.AsSpan(Marker.Length), Json);
            if (dto?.R is not { Length: > 0 and <= 100 } room) return false;
            var kind = dto.T switch { "no" => CallMessageKind.Decline, "yes" => CallMessageKind.Answer, "end" => CallMessageKind.Cancel, _ => (CallMessageKind?)null };
            if (kind == null) return false;
            message = new CallMessage(kind.Value, room);
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private sealed class Dto
    {
        public string? T { get; set; }
        public string? R { get; set; }
    }
}

public enum CallMessageKind
{
    /// <summary>"No": the person called does not want to answer.</summary>
    Decline,
    /// <summary>The caller hung up (or gave up) before an answer.</summary>
    Cancel,
    /// <summary>The person called answered. The caller needs nothing of it (they see the voice); it is for the person's other devices, which stop ringing.</summary>
    Answer,
}
