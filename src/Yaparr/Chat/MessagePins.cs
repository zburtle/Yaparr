using System.Security.Cryptography;
using System.Text;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>How many messages a text channel can have pinned, and how many removed pins are remembered.</summary>
public static class PinLimits
{
    /// <summary>Pins a channel can have at a time.</summary>
    public const int PerChannel = 50;

    /// <summary>Longest copy of a message's words a pin keeps (longer ones are cut).</summary>
    public const int MaxText = 500;

    /// <summary>Removed pins remembered per person, so that the removal reaches people who were away; older ones are forgotten.</summary>
    public const int RemovedPerMember = 50;
}

/// <summary>A message pinned in a text channel of a room.</summary>
/// <param name="Id">The pin's id (what <c>UnpinMessage</c> takes).</param>
/// <param name="Channel">The text channel the message is in.</param>
/// <param name="MessageKey">The key of the pinned message (what <see cref="ChatMessage"/> ids make with their sender: see <c>SignedMessage.KeyOf</c>), to jump to it when it is on show.</param>
/// <param name="Author">The device that sent the message, and the name it went by.</param>
/// <param name="Text">The words of the message as they were when it was pinned: the pin still shows them after the message is gone from the catch-up window.</param>
/// <param name="Edited"><see cref="Text"/> is the edited words of the message (the pin follows <c>EditMessage</c> while the message is held).</param>
/// <param name="PinnedBy">The device that pinned it, and the name it went by.</param>
public sealed record PinnedMessage(string Id, string Channel, string MessageKey, PeerId Author, string AuthorName, string Text, DateTimeOffset MessageTime,
    PeerId PinnedBy, string PinnedByName, DateTimeOffset PinnedAt, bool Edited = false);

/// <summary>
/// A signed statement by a room member that a message is pinned in a channel (or that the pin was taken down again). <c>At</c> is when it was pinned and never
/// changes; <c>Ts</c> is the time of this statement (the same for a pin, later for its removal). <c>Id</c> is made from the signer, the message and <c>At</c>,
/// so nobody can write a statement about someone else's pin.
/// </summary>
public sealed record StoredPin(string From, string Pub, string Id, string Chan, string MsgKey, string MsgFrom, string MsgName, string PinnerName, string Text,
    long MsgTs, long At, long Ts, bool Deleted, string Sig,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PqSignature[]? Pq = null);

internal static class SignedPin
{
    private const int MaxName = 64;
    private static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);

    public static string IdOf(string from, string channel, string messageKey, long at) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"pin:{from}:{channel}:{messageKey}:{at}")))[..16].ToLowerInvariant();

    public static StoredPin Create(PeerIdentity identity, string roomKey, string channel, string messageKey, string messageFrom, string messageName, string pinnerName,
        string text, long messageTs, long at)
    {
        var unsigned = new StoredPin(identity.Id.Value, Convert.ToBase64String(identity.PublicKey), IdOf(identity.Id.Value, channel, messageKey, at), channel, messageKey, messageFrom,
            Clip(messageName, MaxName), Clip(pinnerName, MaxName), Clip(text, PinLimits.MaxText), messageTs, at, at, false, "");
        return Sign(identity, roomKey, unsigned);
    }

    /// <summary>The removal of one's own pin: the same pin, later, marked deleted.</summary>
    public static StoredPin CreateRemoval(PeerIdentity identity, string roomKey, StoredPin pin, long timestamp) =>
        Sign(identity, roomKey, pin with { Ts = timestamp, Deleted = true, Pq = null });

    private static StoredPin Sign(PeerIdentity identity, string roomKey, StoredPin unsigned) =>
        unsigned with { Sig = Convert.ToBase64String(identity.Sign(Payload(roomKey, unsigned))) };

    public static bool Verify(StoredPin p, string roomKey)
    {
        if (p.From is null || p.Pub is null || p.Id is null || p.Chan is null || p.MsgKey is null || p.MsgFrom is null || p.MsgName is null || p.PinnerName is null || p.Text is null || p.Sig is null) return false;
        if (!IsHex(p.Id, 16) || !IsHex(p.Chan, 16) || !IsHex(p.MsgKey, 32) || !IsHex(p.MsgFrom, 64) || p.Chan == RoomChannels.StartMarker) return false;
        if (p.MsgName.Length > MaxName || p.PinnerName.Length > MaxName || p.Text.Length > PinLimits.MaxText) return false;
        if (p.At <= 0 || p.Ts < p.At || p.Ts > DateTimeOffset.UtcNow.Add(MaxFutureSkew).ToUnixTimeMilliseconds()) return false;
        if (p.Id != IdOf(p.From, p.Chan, p.MsgKey, p.At)) return false;
        try
        {
            var pub = Convert.FromBase64String(p.Pub);
            return PeerId.FromPublicKey(pub).Value == p.From && PeerIdentity.Verify(pub, Payload(roomKey, p), Convert.FromBase64String(p.Sig));
        }
        catch (FormatException) { return false; }
    }

    /// <summary>What the signatures are over.</summary>
    public static byte[] PqPayload(string roomKey, StoredPin p) => Payload(roomKey, p);

    private static byte[] Payload(string roomKey, StoredPin p)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("yaparr-pin-v1"); w.Write(roomKey); w.Write(p.From); w.Write(p.Id); w.Write(p.Chan); w.Write(p.MsgKey); w.Write(p.MsgFrom);
            w.Write(p.MsgName); w.Write(p.PinnerName); w.Write(p.Text); w.Write(p.MsgTs); w.Write(p.At); w.Write(p.Ts); w.Write(p.Deleted);
        }
        return ms.ToArray();
    }

    private static bool IsHex(string s, int length) => s.Length == length && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    // Not through the middle of a pair of surrogates: half of one does not survive being sent, and the signature would not match.
    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];
}
