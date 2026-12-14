using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Yaparr.AppCore;
using Yaparr.Discovery;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>A node behind a reverse proxy that forwards UDP to it: it is told its public address, and everyone arrives from the proxy.</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class ProxyAddressTests
{
    // Forwards as a UDP proxy does: one socket of its own towards the target for each caller, so the target never sees who calls. Like Traefik, it
    // forgets a caller after three quiet seconds, and whatever comes next goes from a new socket.
    private sealed class Forwarder : IDisposable
    {
        private readonly UdpClient _public = new(new IPEndPoint(IPAddress.Loopback, 0));
        private const long ForgetsAfterMs = 3000;
        private readonly ConcurrentDictionary<IPEndPoint, Caller> _sessions = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly IPEndPoint _target;
        private int _opened;

        private sealed class Caller
        {
            public required UdpClient Socket;
            public long LastAt = Environment.TickCount64;
            public bool Quiet => Environment.TickCount64 - LastAt > ForgetsAfterMs;
        }

        public Forwarder(int targetPort)
        {
            _target = new IPEndPoint(IPAddress.Loopback, targetPort);
            _ = Run(_public, (from, data) =>
            {
                if (_sessions.TryGetValue(from, out var old) && old.Quiet && _sessions.TryRemove(from, out _)) old.Socket.Dispose();
                var session = _sessions.GetOrAdd(from, Session);
                session.LastAt = Environment.TickCount64;
                return session.Socket.SendAsync(data, _target).AsTask();
            });
        }

        public IPEndPoint EndPoint => (IPEndPoint)_public.Client.LocalEndPoint!;

        /// <summary>How many times a caller was new to it: more than the callers there are means it forgot one.</summary>
        public int Opened => Volatile.Read(ref _opened);

        private Caller Session(IPEndPoint caller)
        {
            Interlocked.Increment(ref _opened);
            var session = new Caller { Socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)) };
            _ = Run(session.Socket, (_, data) =>
            {
                if (session.Quiet) return Task.CompletedTask;
                session.LastAt = Environment.TickCount64;
                return _public.SendAsync(data, caller).AsTask();
            });
            return session;
        }

        private async Task Run(UdpClient socket, Func<IPEndPoint, byte[], Task> forward)
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var got = await socket.ReceiveAsync(_cts.Token);
                    await forward(got.RemoteEndPoint, got.Buffer);
                }
                catch (SocketException) { }     // a side that has closed
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _public.Dispose();
            foreach (var s in _sessions.Values) s.Socket.Dispose();
        }
    }

    [Fact]
    public async Task A_device_is_reached_through_the_proxy_at_the_public_address_it_is_given()
    {
        var hub = new InMemoryDiscoveryHub();
        var account = Yaparr.Identity.PeerIdentity.Generate();
        using var relay = TestUtil.NewNode(hub, "relay", identity: account.CreateDevice());
        using var phone = TestUtil.NewNode(hub, "phone", identity: account.CreateDevice());
        using var proxy = new Forwarder(relay.LocalPort);
        // The two cannot reach each other except through the proxy.
        relay.Mux.OutboundFilter = (_, to) => to.Port != phone.LocalPort;
        phone.Mux.OutboundFilter = (_, to) => to.Port != relay.LocalPort;
        relay.PublicEndPoint = proxy.EndPoint;
        relay.Start();
        phone.Start();
        await Task.Delay(500);
        Assert.Null(phone.Network.Get(relay.Id));

        // What an address record would tell the phone.
        phone.Network.Connect(proxy.EndPoint);
        await TestUtil.WaitFor(() => phone.Network.Get(relay.Id) is { State: ConnectionState.Established }, 20_000);
        var connection = phone.Network.Get(relay.Id)!;
        Assert.Equal(proxy.EndPoint, connection.RemoteEndPoint);

        // Longer than a keepalive's ten seconds: the proxy has not forgotten the phone, and the connection is the same one.
        await Task.Delay(12_000);
        Assert.Equal(1, proxy.Opened);
        Assert.Same(connection, phone.Network.Get(relay.Id));
        Assert.True(Environment.TickCount64 - connection.LastReceivedAt < 3000);
    }

    [Fact]
    public void Behind_a_proxy_a_local_address_may_do_what_all_may_and_others_no_more_than_before()
    {
        using var node = TestUtil.NewNode(new InMemoryDiscoveryHub(), "relay");
        var local = new IPEndPoint(IPAddress.Parse("172.18.0.3"), 1000);
        var stranger = new IPEndPoint(IPAddress.Parse("203.0.113.9"), 1000);
        node.PublicEndPoint = new IPEndPoint(IPAddress.Parse("198.51.100.1"), 41000);

        Assert.Equal(120, Enumerable.Range(0, 200).Count(_ => node.Network.AllowNewInbound(local)));
        Assert.Equal(30, Enumerable.Range(0, 200).Count(_ => node.Network.AllowNewInbound(stranger)));
    }

    [Fact]
    public void Its_own_router_being_strict_does_not_matter_once_it_has_a_public_address()
    {
        using var node = TestUtil.NewNode(new InMemoryDiscoveryHub(), "relay");
        Assert.Null(node.PublicEndPoint);
        node.PublicEndPoint = new IPEndPoint(IPAddress.Parse("198.51.100.1"), 41000);
        Assert.False(node.HasStrictRouter);
    }

    [Theory]
    [InlineData("relay.example.com:41000", true)]
    [InlineData("203.0.113.7:41000", true)]
    [InlineData("relay.example.com", false)]
    [InlineData("relay.example.com:0", false)]
    [InlineData("https://relay.example.com:41000", false)]
    [InlineData("", false)]
    public void A_public_address_is_a_name_or_an_IPv4_address_with_a_port(string value, bool good) =>
        Assert.Equal(good, HeadlessDevice.TryReadAddress(value, out _, out _));
}
