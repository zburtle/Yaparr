using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Yaparr.Transport;

namespace Yaparr.Vpn;

/// <summary>
/// Asks the VPN's gateway to forward a public port to us, with NAT-PMP (RFC 6886) sent through the tunnel, and keeps asking so the port stays open.
/// Proton VPN does this for a configuration made with NAT-PMP (port forwarding) turned on; a server that does not simply never answers.
/// <para>The request names our own port as the internal one, so one public port carries both directions. The lease is short (Proton gives 60
/// seconds), and the port changes when the VPN reconnects to its server.</para>
/// </summary>
internal sealed class TunnelPortMapper : IDisposable
{
    public const int GatewayPort = 5351;
    private const uint LeaseSeconds = 60;
    private const int Attempts = 3, FailuresBeforeGivingUpSlowly = 4, LostAfter = 2;

    private readonly WireGuardTunnel _tunnel;
    private readonly int _internalPort;
    private readonly Action<string>? _log;
    private readonly TimeSpan _attempt, _renew, _idle;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _round = new(1, 1);
    private TaskCompletionSource<int>? _mapped;
    private TaskCompletionSource<IPAddress>? _external;
    private IPAddress _address = IPAddress.Any;
    private int _port, _failures, _renewing;

    public TunnelPortMapper(WireGuardTunnel tunnel, IPAddress gateway, int internalPort, Action<string>? log = null,
        TimeSpan? attempt = null, TimeSpan? renew = null, TimeSpan? idle = null)
    {
        _tunnel = tunnel;
        _internalPort = internalPort;
        _log = log;
        _attempt = attempt ?? TimeSpan.FromMilliseconds(700);   // about two seconds in all, as long as a router is waited for
        _renew = renew ?? TimeSpan.FromSeconds(LeaseSeconds / 2);
        _idle = idle ?? TimeSpan.FromMinutes(5);
        tunnel.PortReply = Handle;
        tunnel.PortGateway = gateway;
    }

    /// <summary>
    /// The port forwarded to us, or null. The address is <see cref="IPAddress.Any"/> while the gateway has not said what it is: the port is then
    /// reached at whatever address the VPN is seen at.
    /// </summary>
    public PortMapping? Mapping { get; private set; }

    /// <summary>The forwarded port or its address changed, or the port was lost (null). Raised only by the renewals, not by <see cref="MapAsync"/>.</summary>
    public event Action<PortMapping?>? Changed;

    /// <summary>The VPN's gateway for a configuration, by convention the first address of the tunnel's own network (Proton: 10.2.0.1), or null.</summary>
    public static IPAddress? GatewayFor(WireGuardConfig config)
    {
        var own = config.AddressFor(AddressFamily.InterNetwork);
        if (own == null || !PeerNetwork.IsLocalAddress(own)) return null;
        var bytes = own.GetAddressBytes();
        if (bytes[3] == 1) return null;
        bytes[3] = 1;
        return new IPAddress(bytes);
    }

    /// <summary>Asks once, then keeps renewing (or trying again) until disposed. Null if the gateway did not answer this time.</summary>
    public async Task<PortMapping?> MapAsync(CancellationToken ct = default)
    {
        var mapping = await AskAsync(ct).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _renewing, 1) == 0) _ = Task.Run(RenewAsync);
        return mapping;
    }

    private async Task RenewAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                // A gateway that never offered a port is asked less often after a while.
                var wait = Mapping == null && _failures >= FailuresBeforeGivingUpSlowly ? _idle : _renew;
                await Task.Delay(wait, _cts.Token).ConfigureAwait(false);
                var before = Mapping;
                var now = await AskAsync(_cts.Token).ConfigureAwait(false);
                if (!Equals(before?.ExternalEndPoint, now?.ExternalEndPoint) && !_cts.IsCancellationRequested) Changed?.Invoke(now);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<PortMapping?> AskAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        await _round.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var mapped = _mapped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var external = _external = new(TaskCreationOptions.RunContinuationsAsynchronously);
            for (int i = 0; i < Attempts && !mapped.Task.IsCompleted; i++)
            {
                // The address is asked for alongside; the mapping does not wait for it (Proton's first answer to it can be late).
                if (!external.Task.IsCompleted) _tunnel.SendToPortGateway(new byte[] { 0, 0 });
                _tunnel.SendToPortGateway(Request(LeaseSeconds));
                await Task.WhenAny(mapped.Task, Task.Delay(_attempt, linked.Token)).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
            }

            if (!mapped.Task.IsCompleted)
            {
                if (++_failures >= LostAfter && Mapping != null)
                {
                    _log?.Invoke("VPN port forwarding was lost");
                    Mapping = null;
                    _port = 0;
                    _tunnel.Forwarding = false;
                }
                return Mapping;
            }

            _failures = 0;
            if (external.Task.IsCompletedSuccessfully) _address = external.Task.Result;
            int port = mapped.Task.Result;
            var next = new PortMapping("VPN", new IPEndPoint(_address, port), (int)LeaseSeconds);
            if (port != _port) _log?.Invoke($"the VPN forwards port {port} to us");
            _port = port;
            return Mapping = next;
        }
        finally { _round.Release(); }
    }

    private byte[] Request(uint lifetime)
    {
        var request = new byte[12];
        request[1] = 1;   // map UDP
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), (ushort)_internalPort);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), (ushort)(lifetime == 0 ? 0 : _port));
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(8), lifetime);
        return request;
    }

    private void Handle(ReadOnlyMemory<byte> packet)
    {
        var reply = packet.Span;
        if (reply.Length < 12 || reply[0] != 0 || BinaryPrimitives.ReadUInt16BigEndian(reply[2..]) != 0) return;
        if (reply[1] == 128) _external?.TrySetResult(new IPAddress(reply.Slice(8, 4)));
        else if (reply[1] == 129 && reply.Length >= 16 && BinaryPrimitives.ReadUInt16BigEndian(reply[8..]) == _internalPort)
        {
            int port = BinaryPrimitives.ReadUInt16BigEndian(reply[10..]);
            if (port == 0 || BinaryPrimitives.ReadUInt32BigEndian(reply[12..]) == 0) return;
            // Peers can arrive on the port from now on, and the tunnel has to carry our answers back the way they came.
            _tunnel.Forwarding = true;
            _mapped?.TrySetResult(port);
        }
    }

    /// <summary>Gives the port back, if there is one, and stops asking. Call while the tunnel is still up.</summary>
    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        if (Mapping != null) _tunnel.SendToPortGateway(Request(0));
        Mapping = null;
    }
}
