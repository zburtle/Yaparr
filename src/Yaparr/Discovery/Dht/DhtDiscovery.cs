using System.Net;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Discovery.Dht;

public sealed class DhtDiscovery : IPeerDiscovery, IPeerRecords
{
    private readonly DhtNode _node;
    private readonly PeerIdentity? _identity;
    private long _lastSeq;

    /// <param name="identity">Needed to publish our own address record; without it only lookups work.</param>
    public DhtDiscovery(UdpMux mux, DhtOptions? options = null, PeerIdentity? identity = null)
    {
        _node = new DhtNode(mux, options);
        _identity = identity;
    }

    public DhtNode Node => _node;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long At, IReadOnlyList<IPEndPoint> Peers)> _recent = new();
    // What an announcement just found is reused for a moment; a search a few seconds later asks again, because
    // someone else may have announced since.
    private static readonly long ReuseMs = 3_000;

    public async Task AnnounceAsync(byte[] topic, CancellationToken ct = default)
    {
        var (_, peers) = await _node.AnnounceAndFindAsync(topic, ct).ConfigureAwait(false);
        _recent[Convert.ToHexString(topic)] = (Environment.TickCount64, peers);
    }

    public Task<IReadOnlyList<IPEndPoint>> FindPeersAsync(byte[] topic, CancellationToken ct = default) =>
        _recent.TryGetValue(Convert.ToHexString(topic), out var r) && Environment.TickCount64 - r.At < ReuseMs
            ? Task.FromResult(r.Peers)
            : _node.GetPeersAsync(topic, ct);

    public async Task<int> PublishAsync(IReadOnlyList<IPEndPoint> endpoints, CancellationToken ct = default)
    {
        if (_identity == null || endpoints.Count == 0) return 0;

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // The sequence number must go up with every update, also across restarts, so use the clock.
        long seq = Math.Max(Interlocked.Read(ref _lastSeq) + 1, now);
        Interlocked.Exchange(ref _lastSeq, seq);

        var value = PeerRecord.Encode(_identity, endpoints, now);
        var (seed, publicKey) = PeerRecord.DeriveKey(_identity.Id);
        int stored = await _node.PutMutableAsync(seed, publicKey, PeerRecord.SaltBytes, seq, value, ct).ConfigureAwait(false);
        if (stored > 0) await PublishDeviceIndexAsync(ct).ConfigureAwait(false);
        return stored;
    }

    // A device that is not the first of its account adds itself to the list of the account's devices, so that others who know only the account id can find it too.
    // The list is read, this device put in it and written back; two devices doing that at once can lose one entry, which comes back at its next refresh.
    private async Task PublishDeviceIndexAsync(CancellationToken ct)
    {
        if (_identity?.DeviceCertificate is not { } certificate) return;
        try
        {
            var (seed, publicKey) = PeerRecord.DeriveKey(_identity.AccountId);
            var existing = await _node.GetMutableAsync(publicKey, DeviceIndex.SaltBytes, ct).ConfigureAwait(false);
            var devices = new List<DeviceIndex.Entry> { new(_identity.Id, _identity.PublicKey, certificate) };
            if (existing != null) devices.AddRange(DeviceIndex.Decode(_identity.AccountId, existing.Value).Where(e => e.Id != _identity.Id));
            long seq = Math.Max(Math.Max(existing?.Seq + 1 ?? 0, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), Interlocked.Read(ref _lastIndexSeq) + 1);
            Interlocked.Exchange(ref _lastIndexSeq, seq);
            await _node.PutMutableAsync(seed, publicKey, DeviceIndex.SaltBytes, seq, DeviceIndex.Encode(_identity.AccountPublicKey, devices), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and (ArgumentException or InvalidOperationException or IOException or System.Net.Sockets.SocketException)) { }
    }

    private long _lastIndexSeq;

    public async Task<IReadOnlyList<IPEndPoint>> LookupAccountAsync(PeerId account, CancellationToken ct = default)
    {
        var (_, publicKey) = PeerRecord.DeriveKey(account);
        var item = await _node.GetMutableAsync(publicKey, DeviceIndex.SaltBytes, ct).ConfigureAwait(false);
        if (item == null) return Array.Empty<IPEndPoint>();
        var devices = DeviceIndex.Decode(account, item.Value);
        var found = await Task.WhenAll(devices.Select(d => LookupAsync(d.Id, ct))).ConfigureAwait(false);
        return found.SelectMany(x => x).Distinct().ToList();
    }

    public async Task<IReadOnlyList<IPEndPoint>> LookupAsync(PeerId peer, CancellationToken ct = default)
    {
        var (_, publicKey) = PeerRecord.DeriveKey(peer);
        var item = await _node.GetMutableAsync(publicKey, PeerRecord.SaltBytes, ct).ConfigureAwait(false);
        if (item == null) return Array.Empty<IPEndPoint>();
        return PeerRecord.Decode(peer, item.Value)?.EndPoints ?? (IReadOnlyList<IPEndPoint>)Array.Empty<IPEndPoint>();
    }

    public void Dispose() => _node.Dispose();
}
