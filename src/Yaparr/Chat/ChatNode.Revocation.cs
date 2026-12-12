using System.Text;
using System.Text.Json;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

/// <summary>A person's statement that one of their devices was lost and is to be shut out, signed by another of their devices (with the account's certificate for it).</summary>
public sealed record StoredRevocation(string From, string Pub, string Revoked, long Ts, string Sig, string? Acct = null, string? Cert = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PqSignature[]? Pq = null);

// A lost or stolen device is shut out by a list, not by cryptography: every device of an account holds the account key, so someone who takes the key out of a lost device can make
// a new one. What this stops is the device being used as it is. The statement is signed, passed from neighbour to neighbour like a profile and only ever added to; it can only name
// a device of the account that signed it. Whoever holds it refuses connections and messages from that device, and the device itself, once it hears, stops connecting.
public sealed partial class ChatNode
{
    private const int MaxRevocationsPerAccount = 50, MaxRevocations = 2000;

    private readonly object _revokeGate = new();
    private readonly Dictionary<(PeerId Account, PeerId Device), StoredRevocation> _revocations = new();
    private volatile bool _removedHere;

    /// <summary>Another of your devices removed this one from your account: it no longer connects to anyone.</summary>
    public bool IsRemovedFromAccount => _removedHere;

    /// <summary>This device was just removed from your account.</summary>
    public event Action? RemovedFromAccount;

    /// <summary>A device (of anyone) was shut out. The argument is the device's id.</summary>
    public event Action<PeerId>? DeviceRevoked;

    /// <summary>The devices of your account that have been removed.</summary>
    public IReadOnlyCollection<PeerId> MyRevokedDevices
    {
        get { lock (_revokeGate) return _revocations.Keys.Where(k => k.Account == AccountId).Select(k => k.Device).ToList(); }
    }

    // Whether a device was shut out by its own person.
    private bool IsRevoked(PeerId device) => IsRevoked(AccountOf(device), device);

    private bool IsRevoked(PeerId account, PeerId device)
    {
        lock (_revokeGate) return _revocations.ContainsKey((account, device));
    }

    // A message a removed device wrote after it was removed. What it wrote before stays.
    private bool IsFromRevoked(PeerId device, long ts)
    {
        lock (_revokeGate) return _revocations.TryGetValue((AccountOf(device), device), out var claim) && ts > claim.Ts;
    }

    /// <summary>
    /// Shuts one of your other devices out: it is disconnected, and your devices and the people you talk to stop taking connections and messages from it. There is no taking it
    /// back; the device can be linked again as a new one. It does not stop someone who takes the account key out of the device.
    /// </summary>
    public void RevokeDevice(PeerId device)
    {
        if (device == Id) throw new ArgumentException("A device cannot remove itself; log out instead.", nameof(device));
        if (_removedHere) throw new InvalidOperationException("This device was removed from your account.");
        if (!IsValidPeerId(device.Value)) throw new ArgumentException("That is not a device.", nameof(device));
        long ts = NextTimestamp();
        var payload = RevocationPayload(device.Value, ts);
        var claim = new StoredRevocation(Id.Value, Convert.ToBase64String(_identity.PublicKey), device.Value, ts, Convert.ToBase64String(_identity.Sign(payload)));
        if (_identity.DeviceCertificate != null)
            claim = claim with { Acct = Convert.ToBase64String(_identity.AccountPublicKey), Cert = Convert.ToBase64String(_identity.DeviceCertificate) };
        claim = claim with { Pq = OwnPqFor(AccountId, payload) };
        lock (_revokeGate)
        {
            if (_revocations.ContainsKey((AccountId, device))) return;
            _revocations[(AccountId, device)] = claim;
        }
        SaveRevocations();
        // The removed device is told as well, so that the app on it stops.
        foreach (var peer in _peers.Values) Send(peer.Connection, new Wire { Type = Wire.Revocation, Rvs = new[] { claim } });
        DeviceRevoked?.Invoke(device);
        DropRevoked(device);
    }

    private static byte[] RevocationPayload(string device, long ts)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("yaparr/revoke-device/v1"); w.Write(ts); w.Write(device);
        }
        return ms.ToArray();
    }

    // A claim that checks out: its device key is its signer's, the signature is the device's, it is not from the far future and it names another device. Gives the account.
    private bool TryVerifyRevocation(StoredRevocation claim, out PeerId account)
    {
        account = default;
        if (!IsValidPeerId(claim.Revoked) || claim.Revoked == claim.From || claim.Pub.Length > 200 || claim.Sig.Length > 200) return false;
        if (claim.Ts > DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds()) return false;
        try
        {
            var pub = Convert.FromBase64String(claim.Pub);
            var device = PeerId.FromPublicKey(pub);
            if (device.Value != claim.From || !PeerIdentity.Verify(pub, RevocationPayload(claim.Revoked, claim.Ts), Convert.FromBase64String(claim.Sig))) return false;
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

    private void OnRevocations(PeerState from, StoredRevocation[] claims, IReadOnlyDictionary<string, byte[]> keys)
    {
        bool newKeys = false;
        var news = new List<StoredRevocation>();
        foreach (var sent in claims.Take(MaxRevocationsPerAccount))
        {
            var claim = sent with { Pq = SignedMessage.Trimmed(sent.Pq) };
            if (!TryVerifyRevocation(claim, out var account)) continue;
            if (!TakesPq(account, RevocationPayload(claim.Revoked, claim.Ts), claim.Pq, keys, "a removed device", out _)) continue;
            var target = new PeerId(claim.Revoked);
            lock (_revokeGate)
            {
                // What a removed device says about others does not count.
                if (_revocations.ContainsKey((account, target)) || _revocations.ContainsKey((account, new PeerId(claim.From)))) continue;
                if (_revocations.Count >= MaxRevocations || _revocations.Keys.Count(k => k.Account == account) >= MaxRevocationsPerAccount) continue;
                _revocations[(account, target)] = claim;
                newKeys |= KeepPqKeys(account, claim.Pq, keys);
            }
            news.Add(claim);
        }
        if (newKeys) SavePqKeys();
        if (news.Count == 0) return;
        SaveRevocations();
        foreach (var peer in _peers.Values)
            if (peer.Id != from.Id) Send(peer.Connection, new Wire { Type = Wire.Revocation, Rvs = news.ToArray() });
        bool me = IsRevoked(AccountId, Id) && !_removedHere;
        foreach (var claim in news)
        {
            var target = new PeerId(claim.Revoked);
            DeviceRevoked?.Invoke(target);
            if (target != Id) DropRevoked(target);
        }
        if (me) StopAsRemoved();
    }

    // To someone who has just connected: every removal we know of. Nothing at all when there is none.
    private void SendRevocations(PeerConnection conn)
    {
        List<StoredRevocation> all;
        lock (_revokeGate) all = _revocations.Values.ToList();
        for (int i = 0; i < all.Count; i += MaxRevocationsPerAccount)
            Send(conn, new Wire { Type = Wire.Revocation, Rvs = all.Skip(i).Take(MaxRevocationsPerAccount).ToArray() });
    }

    // A removed device is let go a moment after it has been told, so that the telling arrives.
    private void DropRevoked(PeerId device)
    {
        if (!IsRevoked(device)) return;
        foreach (var room in _rooms.Values) RefreshIndirect(room);   // no longer listed as reachable through someone else
        if (_peers.TryGetValue(device, out var peer)) CloseSoon(peer.Connection);
    }

    private void CloseSoon(PeerConnection conn) => _ = Task.Run(async () =>
    {
        try { await Task.Delay(1000, _cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        conn.Close(notifyPeer: true);
    });

    private void StopAsRemoved()
    {
        _removedHere = true;
        _options.Log?.Invoke("this device was removed from the account: closing every connection");
        foreach (var peer in _peers.Values) CloseSoon(peer.Connection);
        RemovedFromAccount?.Invoke();
    }

    private string? RevocationsPath => _options.PeerCachePath is { Length: > 0 } cache ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(cache))!, "removed-devices.json") : null;

    private void LoadRevocations()
    {
        if (RevocationsPath is not { } file || !File.Exists(file)) return;
        try
        {
            foreach (var claim in JsonSerializer.Deserialize<StoredRevocation[]>(File.ReadAllBytes(file), Json) ?? Array.Empty<StoredRevocation>())
                if (claim != null && TryVerifyRevocation(claim, out var account))
                    lock (_revokeGate) _revocations[(account, new PeerId(claim.Revoked))] = claim;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _options.Log?.Invoke("could not read the removed devices: " + ex.Message);
        }
        _removedHere = IsRevoked(AccountId, Id);
    }

    private void SaveRevocations()
    {
        if (RevocationsPath is not { } file) return;
        try
        {
            lock (_revokeGate) File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(_revocations.Values.ToList(), Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _options.Log?.Invoke("could not save the removed devices: " + ex.Message);
        }
    }
}
