using System.Text;
using System.Text.Json;
using Yaparr.Identity;

namespace Yaparr.Chat;

/// <summary>A person's profile: a short bio and a few links, shown next to their name and picture.</summary>
public sealed record UserProfile(string Bio, IReadOnlyList<string> Links)
{
    public bool IsEmpty => Bio.Length == 0 && Links.Count == 0;
}

/// <summary>One device saying what its person's profile is, signed by the device (and, for a linked device, with the account's certificate for it). An empty one takes the profile away.</summary>
public sealed record StoredProfile(string From, string Pub, string Bio, string[] Links, long Ts, string Sig, string? Acct = null, string? Cert = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PqSignature[]? Pq = null);

// Everything here is opt-in: a person who sets nothing shares nothing, and sends nothing extra. The profile (bio and links) and the custom status (text, emoji, Do Not Disturb)
// are account settings (setting:profile-bio and so on), so they are the same on all of a person's devices and reach the account's cloud copy with the other settings.
// The bio and links also go out as a signed statement passed from neighbour to neighbour like a profile picture; the status travels on the presence beacon of every room.
public sealed partial class ChatNode
{
    /// <summary>The longest bio, in characters; the most links, and the longest one.</summary>
    public const int MaxBio = 280, MaxProfileLinks = 3, MaxProfileLink = 100;

    /// <summary>The longest custom status text, and the longest emoji, in characters.</summary>
    public const int MaxStatusText = SignedPresence.MaxStatus, MaxStatusEmoji = SignedPresence.MaxEmoji;

    private const string BioSetting = "profile-bio", LinksSetting = "profile-links", StatusTextSetting = "status-text", StatusEmojiSetting = "status-emoji", DndSetting = "dnd";
    private const int MaxProfileClaims = 1000;

    private readonly object _profileGate = new();
    private readonly Dictionary<PeerId, StoredProfile> _profileClaims = new();

    /// <summary>The profile of a person (an account) changed, or arrived.</summary>
    public event Action<PeerId>? ProfileChanged;

    /// <summary>Someone else's custom status or Do Not Disturb changed, appeared or went away on their presence: their account.</summary>
    public event Action<PeerId>? StatusSeen;

    private static bool StatusDiffers(StoredPresence? old, StoredPresence now) =>
        (old?.Status, old?.Emoji, old?.Dnd == true, old?.Game, old?.GameId) != (now.Status, now.Emoji, now.Dnd == true, now.Game, now.GameId);

    private GameActivity? _myGame;

    /// <summary>The game you are sharing as playing now, or null. Kept on this device only (it is the game this computer runs, so it is not copied to your other devices).</summary>
    public GameActivity? MyGame { get { lock (_beaconGate) return _myGame; } }

    /// <summary>
    /// Says which game you are playing, or null for none. It goes on your presence in every room, so everyone in them sees it; call it only when the person has chosen to share it.
    /// </summary>
    public void SetPlaying(GameActivity? game)
    {
        if (game != null)
        {
            var name = game.Name.Trim();
            if (name.Length == 0 || name.Any(char.IsControl)) game = null;
            else game = new GameActivity(name.Length <= SignedPresence.MaxGame ? name : name[..SignedPresence.MaxGame], game.AppId);
        }
        lock (_beaconGate)
        {
            if (_myGame == game) return;
            _myGame = game;
        }
        foreach (var room in _rooms.Values) SendPresence(room);
        StatusChanged?.Invoke();
    }

    /// <summary>The game a person (an account) is playing, from their newest presence beacon; null when they share none, are not online, or we have not heard. Only a game the person signed for is shown.</summary>
    public GameActivity? PlayingOf(PeerId account)
    {
        if (account == AccountId) return MyGame;
        StoredPresence? best = null;
        long cutoff = Environment.TickCount64 - (long)PresenceLifetime.TotalMilliseconds;
        foreach (var room in _rooms.Values)
            lock (room.IndirectGate)
                foreach (var entry in room.Presence.Values)
                {
                    var b = entry.Beacon;
                    if (b.Gone || entry.SeenAt < cutoff || best != null && b.Ts <= best.Ts) continue;
                    PeerId owner = SignedPresence.TryGetAccount(b, out _, out var acct) ? acct : new PeerId(b.From);
                    if (owner == account) best = b;
                }
        return best?.Game is { } name ? new GameActivity(name, best.GameId) : null;
    }

    /// <summary>Your custom status changed, here or on another of your devices.</summary>
    public event Action? StatusChanged;

    /// <summary>Your own bio and links, as your account holds them (empty when you have set none).</summary>
    public UserProfile MyProfile
    {
        get
        {
            var all = AccountSettings;
            return new UserProfile(all.GetValueOrDefault(BioSetting, ""), SplitLinks(all.GetValueOrDefault(LinksSetting, "")));
        }
    }

    /// <summary>Your own custom status and Do Not Disturb, as your account holds them (empty when you have set none).</summary>
    public UserStatus MyStatus
    {
        get
        {
            var all = AccountSettings;
            return new UserStatus(all.GetValueOrDefault(StatusTextSetting, ""), all.GetValueOrDefault(StatusEmojiSetting, ""), all.GetValueOrDefault(DndSetting) == "1");
        }
    }

    /// <summary>Whether you have Do Not Disturb on (on any of your devices): the apps send no notifications while it is.</summary>
    public bool DoNotDisturb => MyStatus.Dnd;

    private static string[] SplitLinks(string joined) => joined.Length == 0 ? Array.Empty<string>() : joined.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Whether a link may be shown in a profile: an http or https address, on one line, of a sensible size.</summary>
    public static bool IsProfileLink(string link) =>
        link.Length is > 0 and <= MaxProfileLink && !link.Any(char.IsControl) && !link.Any(char.IsWhiteSpace)
        && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0;

    /// <summary>
    /// Sets your bio and links (shared with everyone in your rooms, and kept the same on your other devices), or clears them (an empty bio and no links).
    /// </summary>
    public void SetProfile(string? bio, IEnumerable<string>? links = null)
    {
        bio = (bio ?? "").Trim();
        if (bio.Length > MaxBio) throw new ArgumentException($"A bio is at most {MaxBio} characters.", nameof(bio));
        if (bio.Any(c => char.IsControl(c) && c is not '\n')) throw new ArgumentException("A bio cannot hold control characters.", nameof(bio));
        var list = (links ?? Array.Empty<string>()).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (list.Length > MaxProfileLinks) throw new ArgumentException($"A profile has at most {MaxProfileLinks} links.", nameof(links));
        if (list.Any(l => !IsProfileLink(l))) throw new ArgumentException("A link has to be an http or https address.", nameof(links));
        SetAccountSetting(BioSetting, bio.Length == 0 ? null : bio);
        SetAccountSetting(LinksSetting, list.Length == 0 ? null : string.Join('\n', list));
        PublishProfile(bio, list);
    }

    /// <summary>
    /// Sets your custom status (text and emoji) and Do Not Disturb, or clears them (an empty status). It goes on your presence in every room, so everyone in them sees it, and is
    /// the same on your other devices. Do Not Disturb also silences notifications on all of them.
    /// </summary>
    public void SetStatus(UserStatus? status)
    {
        status ??= new UserStatus();
        string text = status.Text.Trim(), emoji = status.Emoji.Trim();
        if (text.Length > SignedPresence.MaxStatus) throw new ArgumentException($"A status is at most {SignedPresence.MaxStatus} characters.", nameof(status));
        if (emoji.Length > SignedPresence.MaxEmoji) throw new ArgumentException("That is too long for one emoji.", nameof(status));
        if (text.Any(char.IsControl) || emoji.Any(char.IsControl)) throw new ArgumentException("A status cannot hold control characters.", nameof(status));
        var before = MyStatus;
        SetAccountSetting(StatusTextSetting, text.Length == 0 ? null : text);
        SetAccountSetting(StatusEmojiSetting, emoji.Length == 0 ? null : emoji);
        SetAccountSetting(DndSetting, status.Dnd ? "1" : null);
        if (before == MyStatus) return;
        foreach (var room in _rooms.Values) SendPresence(room);
        StatusChanged?.Invoke();
    }

    /// <summary>
    /// The custom status a person (an account) shows, from the newest presence beacon of theirs we have in any room; null when they have none, are not online, or we have not heard.
    /// Only a status the person signed for is ever shown.
    /// </summary>
    public UserStatus? StatusOf(PeerId account)
    {
        if (account == AccountId) return MyStatus is { IsEmpty: false } mine ? mine : null;
        StoredPresence? best = null;
        long cutoff = Environment.TickCount64 - (long)PresenceLifetime.TotalMilliseconds;
        foreach (var room in _rooms.Values)
            lock (room.IndirectGate)
                foreach (var entry in room.Presence.Values)
                {
                    var b = entry.Beacon;
                    if (b.Gone || entry.SeenAt < cutoff || best != null && b.Ts <= best.Ts) continue;
                    PeerId owner = SignedPresence.TryGetAccount(b, out _, out var acct) ? acct : new PeerId(b.From);
                    if (owner == account) best = b;
                }
        if (best == null || best.Status == null && best.Emoji == null && best.Dnd != true) return null;
        return new UserStatus(best.Status ?? "", best.Emoji ?? "", best.Dnd == true);
    }

    /// <summary>The profile (bio and links) a person has shared, as far as we have heard; null when they have shared none.</summary>
    public UserProfile? ProfileOf(PeerId account)
    {
        if (account == AccountId) return MyProfile is { IsEmpty: false } mine ? mine : null;
        lock (_profileGate)
            return _profileClaims.TryGetValue(account, out var claim) && (claim.Bio.Length > 0 || claim.Links.Length > 0) ? new UserProfile(claim.Bio, claim.Links) : null;
    }

    private static byte[] ProfilePayload(string bio, string[] links, long ts)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("yaparr/profile/v1"); w.Write(ts); w.Write(bio); w.Write(links.Length);
            foreach (var l in links) w.Write(l);
        }
        return ms.ToArray();
    }

    private void PublishProfile(string bio, string[] links)
    {
        long ts = NextTimestamp();
        var payload = ProfilePayload(bio, links, ts);
        var claim = new StoredProfile(Id.Value, Convert.ToBase64String(_identity.PublicKey), bio, links, ts, Convert.ToBase64String(_identity.Sign(payload)));
        if (_identity.DeviceCertificate != null)
            claim = claim with { Acct = Convert.ToBase64String(_identity.AccountPublicKey), Cert = Convert.ToBase64String(_identity.DeviceCertificate) };
        claim = claim with { Pq = OwnPqFor(AccountId, payload) };
        lock (_profileGate) _profileClaims[AccountId] = claim;
        SaveProfiles();
        foreach (var peer in _peers.Values) Send(peer.Connection, new Wire { Type = Wire.Profile, Pfs = new[] { claim } });
        ProfileChanged?.Invoke(AccountId);
    }

    // A claim that checks out: its device key is its sender's, the signature is the device's, the limits hold and it is not from the far future. Gives the account.
    private bool TryVerifyProfile(StoredProfile claim, out PeerId account)
    {
        account = default;
        if (claim.Bio.Length > MaxBio || claim.Links is not { Length: <= MaxProfileLinks } || claim.Links.Any(l => !IsProfileLink(l))) return false;
        if (claim.Pub.Length > 200 || claim.Sig.Length > 200) return false;
        if (claim.Ts > DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds()) return false;
        try
        {
            var pub = Convert.FromBase64String(claim.Pub);
            var device = PeerId.FromPublicKey(pub);
            if (device.Value != claim.From || !PeerIdentity.Verify(pub, ProfilePayload(claim.Bio, claim.Links, claim.Ts), Convert.FromBase64String(claim.Sig))) return false;
            account = device;
            if (claim.Acct != null && claim.Cert != null && claim.Acct.Length <= 200 && claim.Cert.Length <= 400)
            {
                var accountKey = Convert.FromBase64String(claim.Acct);
                if (!PeerIdentity.VerifyDevice(accountKey, pub, Convert.FromBase64String(claim.Cert))) return false;
                account = PeerId.FromPublicKey(accountKey);
            }
            return true;
        }
        catch (FormatException) { return false; }
    }

    private void OnProfileClaims(PeerState from, StoredProfile[] claims, IReadOnlyDictionary<string, byte[]> keys)
    {
        bool newKeys = false;
        var news = new List<StoredProfile>();
        var changed = new List<PeerId>();
        foreach (var sent in claims.Take(ClaimsPerMessage))
        {
            var claim = sent with { Pq = SignedMessage.Trimmed(sent.Pq) };
            if (!TryVerifyProfile(claim, out var account) || IsBlocked(account)) continue;
            if (!TakesPq(account, ProfilePayload(claim.Bio, claim.Links, claim.Ts), claim.Pq, keys, "a profile", out _)) continue;
            lock (_profileGate)
            {
                bool known = _profileClaims.TryGetValue(account, out var old);
                if (known && claim.Ts <= old!.Ts) continue;
                if (!known && _profileClaims.Count >= MaxProfileClaims) continue;
                _profileClaims[account] = claim;
                newKeys |= KeepPqKeys(account, claim.Pq, keys);
            }
            news.Add(claim);
            changed.Add(account);
        }
        if (newKeys) SavePqKeys();
        if (news.Count == 0) return;
        SaveProfiles();
        foreach (var peer in _peers.Values)
            if (peer.Id != from.Id) Send(peer.Connection, new Wire { Type = Wire.Profile, Pfs = news.ToArray() });
        foreach (var account in changed) ProfileChanged?.Invoke(account);
    }

    // To someone who has just connected: every profile we know of. Nothing at all when nobody has shared one.
    private void SendProfiles(PeerState peer)
    {
        List<StoredProfile> all;
        lock (_profileGate) all = _profileClaims.Values.ToList();
        for (int i = 0; i < all.Count; i += ClaimsPerMessage)
            Send(peer.Connection, new Wire { Type = Wire.Profile, Pfs = all.Skip(i).Take(ClaimsPerMessage).ToArray() });
    }

    private void LoadProfiles()
    {
        var dir = _options.AvatarDirectory;
        var file = dir == null ? null : Path.Combine(dir, "profiles.json");
        if (file == null || !File.Exists(file)) return;
        try
        {
            foreach (var claim in JsonSerializer.Deserialize<StoredProfile[]>(File.ReadAllBytes(file), Json) ?? Array.Empty<StoredProfile>())
            {
                if (claim == null || !TryVerifyProfile(claim, out var account)) continue;
                lock (_profileGate) _profileClaims[account] = claim;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _options.Log?.Invoke("could not read the saved profiles: " + ex.Message);
        }
    }

    private void SaveProfiles()
    {
        var dir = _options.AvatarDirectory;
        if (dir == null) return;
        try
        {
            Directory.CreateDirectory(dir);
            List<StoredProfile> claims;
            lock (_profileGate) claims = _profileClaims.Values.ToList();
            File.WriteAllBytes(Path.Combine(dir, "profiles.json"), JsonSerializer.SerializeToUtf8Bytes(claims, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not save the profiles: " + ex.Message);
        }
    }
}
