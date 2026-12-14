using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Yaparr.Chat;
using Yaparr.Transport;
using Yaparr.Vpn;

namespace Yaparr.Tests;

/// <summary>A VPN gateway that forwards ports, behind a <see cref="TestWireGuardServer"/>: it answers NAT-PMP at 10.2.0.1 as Proton's does.</summary>
internal sealed class FakeForwardingGateway
{
    public static readonly IPEndPoint PortMap = new(IPAddress.Parse("10.2.0.1"), 5351);
    public static readonly IPAddress Public = IPAddress.Parse("198.51.100.9");

    public int Port = 41429;
    public bool Silent, NoExternalAddress;
    public readonly List<(int Internal, uint Lifetime)> Requests = new();

    public byte[]? Answer(IPEndPoint to, byte[] payload)
    {
        if (!to.Equals(PortMap) || Silent) return null;
        if (payload.Length == 2)
        {
            if (NoExternalAddress) return null;
            var address = new byte[12];
            address[1] = 128;
            Public.GetAddressBytes().CopyTo(address, 8);
            return address;
        }
        if (payload.Length != 12 || payload[1] != 1) return null;
        int internalPort = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(4));
        uint lifetime = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(8));
        lock (Requests) Requests.Add((internalPort, lifetime));
        var reply = new byte[16];
        reply[1] = 129;
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), (ushort)internalPort);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(10), (ushort)Port);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(12), lifetime);
        return reply;
    }

    public static WireGuardConfig ConfigFor(TestWireGuardServer server) => new()
    {
        PrivateKey = WireGuardCrypto.GeneratePrivateKey(),
        Address = IPAddress.Parse("10.2.0.2"),
        PeerPublicKey = server.PublicKey,
        Endpoint = server.EndPoint.ToString(),
    };
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class VpnPortForwardTests
{
    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) await Task.Delay(25);
        Assert.True(done());
    }

    private static TunnelPortMapper Mapper(WireGuardTunnel tunnel, UdpMux mux) =>
        new(tunnel, IPAddress.Parse("10.2.0.1"), mux.LocalPort, attempt: TimeSpan.FromMilliseconds(100), renew: TimeSpan.FromMilliseconds(150));

    [Theory]
    [InlineData("10.2.0.2", "10.2.0.1")]
    [InlineData("100.64.3.9", "100.64.3.1")]
    [InlineData("10.2.0.1", null)]       // we are the first address ourselves
    [InlineData("203.0.113.7", null)]    // never asked of a public address
    public void The_gateway_is_the_first_address_of_the_tunnels_private_network(string own, string? expected)
    {
        var config = new WireGuardConfig { PrivateKey = new byte[32], Address = IPAddress.Parse(own), PeerPublicKey = new byte[32], Endpoint = "203.0.113.9:51820" };
        Assert.Equal(expected, TunnelPortMapper.GatewayFor(config)?.ToString());
    }

    [Fact]
    public async Task A_port_is_asked_for_our_own_port_kept_open_followed_when_it_changes_and_given_back()
    {
        using var server = new TestWireGuardServer();
        var gateway = new FakeForwardingGateway();
        server.Reply = gateway.Answer;
        using var mux = new UdpMux();
        mux.Start();
        using var tunnel = new WireGuardTunnel(FakeForwardingGateway.ConfigFor(server), mux);
        mux.Tunnel = tunnel;
        Assert.True(await tunnel.ConnectAsync(TimeSpan.FromSeconds(5)));

        var changes = new List<PortMapping?>();
        var mapper = Mapper(tunnel, mux);
        mapper.Changed += m => { lock (changes) changes.Add(m); };
        var mapping = await mapper.MapAsync();

        Assert.Equal("VPN", mapping!.Method);
        Assert.Equal(new IPEndPoint(FakeForwardingGateway.Public, 41429), mapping.ExternalEndPoint);
        Assert.All(gateway.Requests.ToArray(), r => Assert.Equal((mux.LocalPort, 60u), r));
        await Until(() => { lock (gateway.Requests) return gateway.Requests.Count >= 3; });   // renewed
        lock (changes) Assert.Empty(changes);

        gateway.Port = 50000;
        await Until(() => mapper.Mapping?.ExternalEndPoint.Port == 50000);
        await Until(() => { lock (changes) return changes.Count == 1; });

        mapper.Dispose();
        await Until(() => { lock (gateway.Requests) return gateway.Requests.Any(r => r.Lifetime == 0); });
    }

    [Fact]
    public async Task A_port_that_stops_being_renewed_is_reported_lost()
    {
        using var server = new TestWireGuardServer();
        var gateway = new FakeForwardingGateway();
        server.Reply = gateway.Answer;
        using var mux = new UdpMux();
        mux.Start();
        using var tunnel = new WireGuardTunnel(FakeForwardingGateway.ConfigFor(server), mux);
        mux.Tunnel = tunnel;
        Assert.True(await tunnel.ConnectAsync(TimeSpan.FromSeconds(5)));
        using var mapper = Mapper(tunnel, mux);
        var lost = new TaskCompletionSource();
        mapper.Changed += m => { if (m == null) lost.TrySetResult(); };
        Assert.NotNull(await mapper.MapAsync());

        gateway.Silent = true;
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(mapper.Mapping);
        Assert.False(tunnel.Forwarding);
    }

    [Fact]
    public async Task People_arriving_on_the_port_look_like_the_gateway_and_are_answered_through_the_tunnel()
    {
        using var server = new TestWireGuardServer();
        var gateway = new FakeForwardingGateway();
        server.Reply = gateway.Answer;
        using var mux = new UdpMux();
        var arrived = new TaskCompletionSource<IPEndPoint>();
        mux.AddHandler((packet, from) =>
        {
            if (packet.Length == 3) arrived.TrySetResult(from);
            return true;
        });
        mux.Start();
        using var tunnel = new WireGuardTunnel(FakeForwardingGateway.ConfigFor(server), mux);
        mux.Tunnel = tunnel;
        Assert.True(await tunnel.ConnectAsync(TimeSpan.FromSeconds(5)));
        var peer = new IPEndPoint(IPAddress.Parse("10.2.0.1"), 40123);

        // Before a port is forwarded that address is just a local one, and is not sent through the tunnel.
        tunnel.PortGateway = peer.Address;
        Assert.False(tunnel.TrySend(new byte[] { 1 }, peer));

        using var mapper = Mapper(tunnel, mux);
        Assert.NotNull(await mapper.MapAsync());
        await server.SendToClient(peer, new byte[] { 7, 8, 9 });
        Assert.Equal(peer, await arrived.Task.WaitAsync(TimeSpan.FromSeconds(3)));

        mux.Send(new byte[] { 4, 5, 6, 7 }, peer);
        await Until(() => { lock (server.Received) return server.Received.Any(r => r.To.Equals(peer) && r.Payload.Length == 4); });
    }

    [Fact]
    public async Task A_gateway_that_says_nothing_offers_no_port()
    {
        using var server = new TestWireGuardServer();
        var gateway = new FakeForwardingGateway { Silent = true };
        server.Reply = gateway.Answer;
        using var mux = new UdpMux();
        mux.Start();
        using var tunnel = new WireGuardTunnel(FakeForwardingGateway.ConfigFor(server), mux);
        mux.Tunnel = tunnel;
        Assert.True(await tunnel.ConnectAsync(TimeSpan.FromSeconds(5)));
        using var mapper = Mapper(tunnel, mux);

        Assert.Null(await mapper.MapAsync());
        Assert.False(tunnel.Forwarding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // the gateway does not say its address: it is the one STUN sees
    public async Task A_node_on_such_a_vpn_shows_and_advertises_the_forwarded_port(bool noExternalAddress)
    {
        using var server = new TestWireGuardServer();
        var gateway = new FakeForwardingGateway { NoExternalAddress = noExternalAddress };
        server.Reply = (to, payload) =>
        {
            if (StunMessage.Decode(payload) is { } request)
                return new StunMessage(StunType.BindingSuccess, request.TransactionId)
                    .AddXorAddress(StunAttr.XorMappedAddress, new IPEndPoint(FakeForwardingGateway.Public, 41429)).Encode();
            return gateway.Answer(to, payload);
        };
        await using var node = new NodeUnderTest(new ChatNode(new ChatNodeOptions
        {
            DisplayName = "behind",
            Traversal = new TraversalOptions { StunServers = new[] { "203.0.113.7:3478", "203.0.113.8:3478" } },
            TraversalForTests = true,
            DiscoveryFactory = _ => new FixedDiscovery(() => Array.Empty<IPEndPoint>()),
            MeasureUpload = false,
        }));

        Assert.True(await node.Node.ConnectVpnAsync(FakeForwardingGateway.ConfigFor(server)));

        var mapping = node.Node.NetworkStatus.Mapping;
        Assert.Equal(new IPEndPoint(FakeForwardingGateway.Public, 41429), mapping!.ExternalEndPoint);
        Assert.Contains("VPN port 41429 open", node.Node.NetworkStatus.Describe());
        Assert.True(node.Node.Network.SharesProxyAddress);

        await node.Node.DisconnectVpnAsync();
        Assert.False(node.Node.Network.SharesProxyAddress);
        Assert.Contains(gateway.Requests.ToArray(), r => r.Lifetime == 0);
    }

    private sealed class NodeUnderTest(ChatNode node) : IAsyncDisposable
    {
        public ChatNode Node { get; } = node;
        public ValueTask DisposeAsync() { Node.Dispose(); return ValueTask.CompletedTask; }
    }
}
