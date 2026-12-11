using System.Collections.Concurrent;
using System.Security.Cryptography;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Chat;

/// <summary>What a device that has made a link code (see <see cref="ChatNode.OfferLink"/>) waits for: <see cref="Result"/> is true once a device has been linked with it.</summary>
public sealed class LinkOffer : IDisposable
{
    internal const int MaxWrongTries = 3;

    private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action<LinkOffer> _ended;
    internal int Wrong;
    private int _state;   // 0 open, 1 used, 2 over

    internal LinkOffer(string passphrase, DateTimeOffset expires, Action<LinkOffer> ended)
    {
        Passphrase = passphrase;
        Expires = expires;
        _ended = ended;
    }

    /// <summary>The passphrase the new device needs.</summary>
    public string Passphrase { get; }

    /// <summary>What to show or put in a QR code.</summary>
    public string Code => LinkPairing.Code(Passphrase);

    public DateTimeOffset Expires { get; }

    /// <summary>True when a device was linked with this code; false when the code ran out of time, was cancelled or was tried wrongly too often.</summary>
    public Task<bool> Result => _done.Task;

    internal bool IsOpen => Volatile.Read(ref _state) == 0 && DateTimeOffset.UtcNow < Expires;

    /// <summary>Takes the one use of the code. False if it was already taken, so two devices cannot both be linked with it.</summary>
    internal bool TryUse() => IsOpen && Interlocked.CompareExchange(ref _state, 1, 0) == 0;

    internal void Finish(bool linked)
    {
        Interlocked.Exchange(ref _state, linked ? 1 : 2);
        _done.TrySetResult(linked);
        _ended(this);
    }

    /// <summary>Stops answering to the code.</summary>
    public void Dispose() { if (!_done.Task.IsCompleted) Finish(false); }
}

internal sealed class WireLink
{
    /// <summary>"req" from the new device, "grant" (or "no") from the device that made the code.</summary>
    public string Op { get; set; } = "";

    /// <summary>The nonce of the new device in a request; the nonce of the other in an answer.</summary>
    public string? N { get; set; }

    /// <summary>In a request: the proof that the passphrase is known. In an answer: what is sealed for the new device.</summary>
    public string? P { get; set; }
}

// Linking a device with a one-time code. The device you already use makes a passphrase and waits for it on a meeting place on the network that only the passphrase
// leads to (like finding a room). The new device goes there, proves it knows the passphrase, and is sent a new identity of the account, sealed with a key that comes from the
// passphrase. The code works once: after a device has been linked, a copy of it is no use. It also stops working after ten minutes and after three wrong tries.
public sealed partial class ChatNode
{
    /// <summary>How long a code works.</summary>
    public static readonly TimeSpan LinkCodeLifetime = TimeSpan.FromMinutes(10);

    private readonly List<LinkOffer> _linkOffers = new();

    /// <summary>
    /// Makes a one-time code for another device. The device with the code must be on and connected until the new device has used it. Only a device that holds the account
    /// key can do this (<see cref="PeerIdentity.CanLinkDevices"/>).
    /// </summary>
    public LinkOffer OfferLink(TimeSpan? lifetime = null)
    {
        if (!_identity.CanLinkDevices) throw new InvalidOperationException("This device cannot link others.");
        var offer = new LinkOffer(LinkPairing.NewPassphrase(), DateTimeOffset.UtcNow + (lifetime ?? LinkCodeLifetime), o => { lock (_linkOffers) _linkOffers.Remove(o); });
        lock (_linkOffers) _linkOffers.Add(offer);
        var topic = LinkPairing.Topic(offer.Passphrase);
        foreach (var d in _discoveries)
            _ = RunLoopAsync(() => d.AnnounceAsync(topic, _cts.Token), $"link announce ({d.GetType().Name})", () => !offer.IsOpen);
        _ = Task.Delay(offer.Expires - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1), _cts.Token).ContinueWith(_ => offer.Dispose(), TaskScheduler.Default);
        return offer;
    }

    private void OnLink(PeerState peer, WireLink m)
    {
        if (m.Op != "req" || m.N is not { Length: <= 64 } n || m.P is not { Length: <= 64 } p) return;
        byte[] clientNonce, proof;
        try { clientNonce = Convert.FromBase64String(n); proof = Convert.FromBase64String(p); }
        catch (FormatException) { return; }
        if (clientNonce.Length != 16) return;

        LinkOffer[] open;
        lock (_linkOffers) open = _linkOffers.Where(o => o.IsOpen).ToArray();
        if (open.Length == 0) return;   // nothing is offered here: stay silent, so nobody can tell this device is waiting

        var match = open.FirstOrDefault(o => LinkPairing.ProofOk(o.Passphrase, clientNonce, proof));
        if (match == null)
        {
            // A wrong guess. Three of them and every code that is open is spent, so the passphrase cannot be found by trying.
            foreach (var o in open)
                if (Interlocked.Increment(ref o.Wrong) >= LinkOffer.MaxWrongTries) o.Finish(false);
            Send(peer.Connection, new Wire { Type = Wire.Link, Lnk = new WireLink { Op = "no" } });
            return;
        }
        if (!match.TryUse()) { Send(peer.Connection, new Wire { Type = Wire.Link, Lnk = new WireLink { Op = "no" } }); return; }

        var serverNonce = RandomNumberGenerator.GetBytes(16);
        byte[] sealedBytes;
        try
        {
            using var device = _identity.CreateDevice();
            sealedBytes = LinkPairing.Seal(match.Passphrase, clientNonce, serverNonce, device, DisplayName);
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException)
        {
            match.Finish(false);
            _options.Log?.Invoke("linking a device failed: " + ex.Message);
            return;
        }
        Send(peer.Connection, new Wire { Type = Wire.Link, Lnk = new WireLink { Op = "grant", N = Convert.ToBase64String(serverNonce), P = Convert.ToBase64String(sealedBytes) } });
        _options.Log?.Invoke("a new device was linked with a one-time code");
        match.Finish(true);
    }

    // ---- the new device ----

    private sealed class LinkRequest(string passphrase, byte[] nonce)
    {
        public string Passphrase { get; } = passphrase;
        public byte[] Nonce { get; } = nonce;
        public TaskCompletionSource<LinkedProfile> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private LinkRequest? _linkRequest;

    private void OnLinkAnswer(PeerState peer, WireLink m)
    {
        if (_linkRequest is not { } request || request.Done.Task.IsCompleted) return;
        if (m.Op == "no") { request.Done.TrySetException(new CryptographicException("That code was refused. Check it, or make a new one on your other device.")); return; }
        if (m.Op != "grant" || m.N is not { Length: <= 64 } n || m.P is not { Length: <= 4096 } p) return;
        try { request.Done.TrySetResult(LinkPairing.Unseal(request.Passphrase, request.Nonce, Convert.FromBase64String(n), Convert.FromBase64String(p))); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or System.Text.Json.JsonException) { request.Done.TrySetException(new CryptographicException("That answer was not valid.", ex)); }
    }

    /// <summary>
    /// Asks the device that made a one-time code for an identity of its account. This node is a throwaway one with a key of its own, used only to meet that device. Throws
    /// <see cref="CryptographicException"/> if the code was refused, and <see cref="TimeoutException"/> if the other device could not be found in time.
    /// </summary>
    internal async Task<LinkedProfile> RequestLinkAsync(string passphrase, TimeSpan timeout, CancellationToken ct, string? meetAt = null)
    {
        if (!LinkPairing.TryParseCode(passphrase, out var normal)) throw new FormatException("This is not a Yaparr link code.");
        var request = _linkRequest = new LinkRequest(normal, RandomNumberGenerator.GetBytes(16));
        // The meeting place is the passphrase's; a test can send somewhere else a passphrase that does not fit it.
        var topic = LinkPairing.Topic(meetAt ?? normal);
        var asked = new Dictionary<PeerId, long>();
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!request.Done.Task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Could not find your other device. It needs to be on and connected, and the code is only good for ten minutes.");
            try
            {
                long now = Environment.TickCount64;
                foreach (var endPoint in (await Discovery.FindPeersAsync(topic, ct).ConfigureAwait(false)).Distinct().Where(IsSomeoneElse)
                             .Where(ep => now - _directDialed.GetValueOrDefault(ep.ToString()) > 5_000).Take(MaxSiblingDials))
                {
                    _directDialed[endPoint.ToString()] = now;
                    Network.Connect(endPoint);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _options.Log?.Invoke("looking for the device that made the code failed: " + ex.Message); }

            // Ask each device we are connected to, once: only the one that made the code answers.
            foreach (var peer in _peers.Values.ToArray())
            {
                // ... and again every few seconds, in case it was not listening yet.
                if (asked.TryGetValue(peer.Id, out var when) && Environment.TickCount64 - when < 3_000) continue;
                asked[peer.Id] = Environment.TickCount64;
                var proof = LinkPairing.Proof(normal, request.Nonce);
                Send(peer.Connection, new Wire { Type = Wire.Link, Lnk = new WireLink { Op = "req", N = Convert.ToBase64String(request.Nonce), P = Convert.ToBase64String(proof) } });
            }
            if (await Task.WhenAny(request.Done.Task, Task.Delay(1000, ct)).ConfigureAwait(false) == request.Done.Task) break;
        }
        return await request.Done.Task.ConfigureAwait(false);
    }
}

/// <summary>Links this device to an account with a one-time code made on another device (see <see cref="ChatNode.OfferLink"/>).</summary>
public static class LinkClient
{
    /// <summary>
    /// Finds the device that made the code and gets an identity from it. <paramref name="options"/> makes the settings of a throwaway node for the meeting (the apps give it
    /// their network settings; it needs no folders, history or rooms) given a new key to meet under.
    /// </summary>
    public static async Task<LinkedProfile> LinkAsync(string code, Func<PeerIdentity, ChatNodeOptions> options, TimeSpan? timeout = null, CancellationToken ct = default) =>
        await LinkAsync(code, options, timeout, ct, meetAt: null).ConfigureAwait(false);

    internal static async Task<LinkedProfile> LinkAsync(string code, Func<PeerIdentity, ChatNodeOptions> options, TimeSpan? timeout, CancellationToken ct, string? meetAt)
    {
        if (!LinkPairing.TryParseCode(code, out var passphrase)) throw new FormatException("This is not a Yaparr link code.");
        using var meeting = PeerIdentity.Generate();
        using var node = new ChatNode(options(meeting));
        node.Start();
        return await node.RequestLinkAsync(passphrase, timeout ?? TimeSpan.FromMinutes(2), ct, meetAt).ConfigureAwait(false);
    }
}
