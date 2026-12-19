using System.Text;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <param name="Acct">For a device linked to an account: the account's public key. Not part of the signature, since <paramref name="Cert"/> proves it by itself.</param>
/// <param name="Cert">The account's signature over this device's key, which shows the device belongs to the account.</param>
/// <param name="Status">An optional custom status text (opt-in; null when the person has none).</param>
/// <param name="Emoji">The emoji shown with the status, if any.</param>
/// <param name="Dnd">Do Not Disturb: the person has silenced notifications and says so (null when off).</param>
/// <param name="Sig2">Only with a status or Do Not Disturb: a signature that also covers them. <paramref name="Sig"/> stays the one older versions check, so they still see the person as online, without the status.</param>
/// <param name="Game">Only when the person has chosen to share it: the name of the game they are playing now.</param>
/// <param name="GameId">The game's Steam app id, when it is a Steam game (so a reader can build a store link); null otherwise.</param>
/// <param name="Sig3">Only with a game: a signature that also covers it, in the same way <paramref name="Sig2"/> covers a status.</param>
public sealed record StoredPresence(string From, string Pub, string Name, long Ts, bool Gone, string Sig, string? Acct = null, string? Cert = null,
    string? Status = null, string? Emoji = null, bool? Dnd = null, string? Sig2 = null, string? Game = null, long? GameId = null, string? Sig3 = null);

internal sealed record PresenceEntry(StoredPresence Beacon, long SeenAt);

internal static class SignedPresence
{
    private const int MaxName = 64;
    /// <summary>Longest custom status text, and longest emoji (a few code points with joiners), in characters.</summary>
    public const int MaxStatus = 80, MaxEmoji = 16;
    /// <summary>Longest game name, in characters.</summary>
    public const int MaxGame = 80;
    private static readonly TimeSpan MaxFutureSkew = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public static StoredPresence Create(PeerIdentity identity, string roomKey, string name, long timestamp, bool gone, UserStatus? status = null, GameActivity? game = null)
    {
        var unsigned = new StoredPresence(
            identity.Id.Value, Convert.ToBase64String(identity.PublicKey),
            name.Length <= MaxName ? name : name[..MaxName], timestamp, gone, "");
        var signed = unsigned with { Sig = Convert.ToBase64String(identity.Sign(Payload(roomKey, unsigned))) };
        if (!gone && status is { IsEmpty: false })
        {
            var withStatus = signed with { Status = status.Text.Length > 0 ? status.Text : null, Emoji = status.Emoji.Length > 0 ? status.Emoji : null, Dnd = status.Dnd ? true : null };
            signed = withStatus with { Sig2 = Convert.ToBase64String(identity.Sign(Payload2(roomKey, withStatus))) };
        }
        if (!gone && game != null)
        {
            var withGame = signed with { Game = game.Name, GameId = game.AppId };
            signed = withGame with { Sig3 = Convert.ToBase64String(identity.Sign(Payload3(roomKey, withGame))) };
        }
        // A linked device says whose it is, so that a block of the person reaches it even before we have ever connected to it.
        return identity.DeviceCertificate == null ? signed
            : signed with { Acct = Convert.ToBase64String(identity.AccountPublicKey), Cert = Convert.ToBase64String(identity.DeviceCertificate) };
    }

    /// <summary>The account a device belongs to, when the beacon carries a certificate that proves it.</summary>
    public static bool TryGetAccount(StoredPresence p, out PeerId device, out PeerId account)
    {
        device = default; account = default;
        if (string.IsNullOrEmpty(p.Acct) || string.IsNullOrEmpty(p.Cert) || p.Acct.Length > 200 || p.Cert.Length > 400) return false;
        try
        {
            var pub = Convert.FromBase64String(p.Pub);
            var accountKey = Convert.FromBase64String(p.Acct);
            if (!PeerIdentity.VerifyDevice(accountKey, pub, Convert.FromBase64String(p.Cert))) return false;
            device = PeerId.FromPublicKey(pub);
            account = PeerId.FromPublicKey(accountKey);
            return device.Value == p.From && device != account;
        }
        catch (FormatException) { return false; }
    }

    public static bool Verify(StoredPresence p, string roomKey)
    {
        if (p.Name.Length > MaxName) return false;
        if ((p.Status?.Length ?? 0) > MaxStatus || (p.Emoji?.Length ?? 0) > MaxEmoji || (p.Sig2?.Length ?? 0) > 200
            || (p.Game?.Length ?? 0) > MaxGame || (p.Sig3?.Length ?? 0) > 200) return false;
        var now = DateTimeOffset.UtcNow;
        if (p.Ts > now.Add(MaxFutureSkew).ToUnixTimeMilliseconds() || p.Ts < now.Subtract(MaxAge).ToUnixTimeMilliseconds()) return false;
        try
        {
            var pub = Convert.FromBase64String(p.Pub);
            if (PeerId.FromPublicKey(pub).Value != p.From) return false;
            return PeerIdentity.Verify(pub, Payload(roomKey, p), Convert.FromBase64String(p.Sig));
        }
        catch (FormatException) { return false; }
    }

    /// <summary>The beacon as it is to be trusted: without the status and Do Not Disturb unless the second signature covers them, and without the game unless the third does (the person still counts as online).</summary>
    public static StoredPresence Trusted(StoredPresence p, string roomKey)
    {
        try
        {
            var pub = Convert.FromBase64String(p.Pub);
            if ((p.Status != null || p.Emoji != null || p.Dnd == true)
                && !(p.Sig2 != null && PeerIdentity.Verify(pub, Payload2(roomKey, p), Convert.FromBase64String(p.Sig2))))
                p = p with { Status = null, Emoji = null, Dnd = null };
            if (p.Status == null && p.Emoji == null && p.Dnd != true) p = p with { Sig2 = null };
            if ((p.Game != null || p.GameId != null)
                && !(p.Sig3 != null && p.Game != null && PeerIdentity.Verify(pub, Payload3(roomKey, p), Convert.FromBase64String(p.Sig3))))
                p = p with { Game = null, GameId = null };
            if (p.Game == null) p = p with { Sig3 = null };
            return p;
        }
        catch (FormatException) { return p with { Status = null, Emoji = null, Dnd = null, Sig2 = null, Game = null, GameId = null, Sig3 = null }; }
    }

    private static byte[] Payload3(string roomKey, StoredPresence p)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("yaparr-presence-v3"); w.Write(roomKey); w.Write(p.From); w.Write(p.Name); w.Write(p.Ts); w.Write(p.Gone);
            w.Write(p.Game ?? ""); w.Write(p.GameId ?? 0L);
        }
        return ms.ToArray();
    }

    private static byte[] Payload2(string roomKey, StoredPresence p)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("yaparr-presence-v2"); w.Write(roomKey); w.Write(p.From); w.Write(p.Name); w.Write(p.Ts); w.Write(p.Gone);
            w.Write(p.Status ?? ""); w.Write(p.Emoji ?? ""); w.Write(p.Dnd == true);
        }
        return ms.ToArray();
    }

    private static byte[] Payload(string roomKey, StoredPresence p)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("yaparr-presence-v1"); w.Write(roomKey); w.Write(p.From); w.Write(p.Name); w.Write(p.Ts); w.Write(p.Gone);
        }
        return ms.ToArray();
    }
}

/// <summary>A person's custom status: some text, an emoji, and Do Not Disturb. All of it is optional; an empty one means nothing is shared.</summary>
public sealed record UserStatus(string Text = "", string Emoji = "", bool Dnd = false)
{
    public bool IsEmpty => Text.Length == 0 && Emoji.Length == 0 && !Dnd;
}

/// <summary>A game a person is playing right now and has chosen to share. <paramref name="AppId"/> is its Steam app id when it comes from Steam.</summary>
public sealed record GameActivity(string Name, long? AppId = null);
