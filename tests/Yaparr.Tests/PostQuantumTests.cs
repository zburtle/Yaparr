using System.Net;
using System.Security.Cryptography;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>ML-KEM added to a connection's keys after the ECDH handshake (docs/post-quantum.md).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class PostQuantumTests
{
    // What a datagram of the handshake looks like from outside: its length. A part of an offer is 2 + 8 + (2 + 1000 or 184) + 16, of a reply 2 + 8 + (2 + 1000 or 88) + 16.
    private static bool IsKemPart(ReadOnlyMemory<byte> data) => data.Length is 1028 or 212 or 116;

    private static PeerNetworkOptions Options(bool postQuantum = true) => new() { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = postQuantum };

    private sealed class Peer : IDisposable
    {
        public readonly PeerIdentity Identity = PeerIdentity.Generate();
        public readonly UdpMux Mux = new();
        public readonly PeerNetwork Network;
        public readonly List<byte[]> Received = new();
        public IPEndPoint EndPoint => new(IPAddress.Loopback, Mux.LocalPort);

        public Peer(PeerNetworkOptions? options = null, Func<ReadOnlyMemory<byte>, IPEndPoint, bool>? outbound = null)
        {
            Network = new PeerNetwork(Identity, Mux, options ?? Options());
            Network.RegisterChannel(7, (_, _, data, _) => { lock (Received) Received.Add(data.ToArray()); });
            Mux.OutboundFilter = outbound;
            Mux.Start();
        }

        public void Dispose() { Network.Dispose(); Mux.Dispose(); Identity.Dispose(); }
    }

    private static async Task<(PeerConnection AtA, PeerConnection AtB)> Connect(Peer a, Peer b)
    {
        var atA = a.Network.Connect(b.EndPoint, b.Identity.Id);
        await atA.WhenEstablished.WaitAsync(TimeSpan.FromSeconds(10));
        await TestUtil.WaitFor(() => b.Network.Get(a.Identity.Id) != null, 10_000);
        return (atA, b.Network.Get(a.Identity.Id)!);
    }

    private static async Task CarriesDataBothWays(Peer a, Peer b, PeerConnection atA, PeerConnection atB)
    {
        atA.SendReliable(7, new byte[] { 1, 2, 3 });
        atB.SendReliable(7, new byte[] { 4, 5, 6 });
        await TestUtil.WaitFor(() => { lock (a.Received) lock (b.Received) return a.Received.Count == 1 && b.Received.Count == 1; }, 10_000);
        Assert.Equal(new byte[] { 1, 2, 3 }, b.Received[0]);
        Assert.Equal(new byte[] { 4, 5, 6 }, a.Received[0]);
    }

    [Fact]
    public async Task Two_new_versions_use_both_key_exchanges()
    {
        using var a = new Peer(); using var b = new Peer();
        var (atA, atB) = await Connect(a, b);
        Assert.True(atA.IsPostQuantum);
        Assert.True(atB.IsPostQuantum);
        Assert.Equal(atA.SessionId, atB.SessionId);
        await CarriesDataBothWays(a, b, atA, atB);
    }

    [Theory]
    [InlineData(true)]    // the new version dials
    [InlineData(false)]   // the old one does
    public async Task With_an_older_version_the_connection_is_made_with_ecdh_alone(bool newDials)
    {
        using var newer = new Peer(); using var older = new Peer(Options(postQuantum: false));
        var (first, second) = newDials ? (newer, older) : (older, newer);
        var (atFirst, atSecond) = await Connect(first, second);
        Assert.False(atFirst.IsPostQuantum);
        Assert.False(atSecond.IsPostQuantum);
        Assert.Equal(atFirst.SessionId, atSecond.SessionId);
        await CarriesDataBothWays(first, second, atFirst, atSecond);
    }

    [Fact]
    public async Task Lost_and_repeated_parts_do_not_stop_the_exchange()
    {
        var seen = new int[2];
        // Each side loses the first two parts it sends; later ones, repeats included, get through.
        Func<ReadOnlyMemory<byte>, IPEndPoint, bool> Lossy(int side) => (data, _) => !IsKemPart(data) || Interlocked.Increment(ref seen[side]) > 2;
        using var a = new Peer(outbound: Lossy(0)); using var b = new Peer(outbound: Lossy(1));
        var (atA, atB) = await Connect(a, b);
        Assert.True(atA.IsPostQuantum && atB.IsPostQuantum);
        Assert.True(seen[0] > 2 && seen[1] > 2);
        await CarriesDataBothWays(a, b, atA, atB);
    }

    [Fact]
    public async Task When_the_parts_never_arrive_there_is_no_connection_and_no_going_back_to_ecdh_alone()
    {
        static bool NoParts(ReadOnlyMemory<byte> data, IPEndPoint _) => !IsKemPart(data);
        var options = new PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), ConnectTimeout = TimeSpan.FromSeconds(3) };
        using var a = new Peer(options, NoParts); using var b = new Peer(options, NoParts);
        var atA = a.Network.Connect(b.EndPoint, b.Identity.Id);
        await Assert.ThrowsAsync<IOException>(() => atA.WhenEstablished.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(a.Network.Get(b.Identity.Id));
        Assert.Null(b.Network.Get(a.Identity.Id));
    }

    [Fact]
    public async Task An_answering_ping_that_beats_its_hello_does_not_wait_for_the_hello_to_be_repeated()
    {
        // The answering side sends a sealed ping and then its hello. A ping that gets there first cannot be read, which here is a ping that is lost.
        var options = new PeerNetworkOptions { HelloInterval = TimeSpan.FromSeconds(5) };
        // Which end offers its ML-KEM key depends on the temporary keys, so several connections are made to see both.
        for (int i = 0; i < 8; i++)
        {
            int pings = 0;
            using var a = new Peer(options);
            using var b = new Peer(options, (data, _) => data.Length != 28 || Interlocked.Increment(ref pings) > 1);
            var atA = a.Network.Connect(b.EndPoint, b.Identity.Id);
            await atA.WhenEstablished.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(atA.IsPostQuantum);
        }
    }

    [Fact]
    public async Task A_peer_that_restarts_gets_a_new_post_quantum_connection()
    {
        using var b = new Peer();
        using var identity = PeerIdentity.Generate();
        byte[] before;
        {
            using var mux1 = new UdpMux(); using var net1 = new PeerNetwork(identity, mux1, Options());
            mux1.Start();
            var first = net1.Connect(b.EndPoint, b.Identity.Id);
            await first.WhenEstablished.WaitAsync(TimeSpan.FromSeconds(10));
            before = first.SessionId!;
        }
        using var mux2 = new UdpMux(); using var net2 = new PeerNetwork(identity, mux2, Options());
        mux2.Start();
        var again = net2.Connect(b.EndPoint, b.Identity.Id);
        await again.WhenEstablished.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(again.IsPostQuantum);
        Assert.NotEqual(before, again.SessionId);
        await TestUtil.WaitFor(() => b.Network.Get(identity.Id)?.SessionId?.AsSpan().SequenceEqual(again.SessionId) == true, 10_000);
        again.SendReliable(7, new byte[] { 9 });
        await TestUtil.WaitFor(() => { lock (b.Received) return b.Received.Count == 1; }, 10_000);
    }

    [Fact]
    public async Task A_connection_through_a_member_is_post_quantum_too()
    {
        var hub = new InMemoryDiscoveryHub();
        using var middle = TestUtil.NewNode(hub, "middle");
        using var a = TestUtil.NewNode(hub, "a");
        using var b = TestUtil.NewNode(hub, "b");
        a.Mux.OutboundFilter = (_, to) => to.Port != b.LocalPort;
        b.Mux.OutboundFilter = (_, to) => to.Port != a.LocalPort;

        await middle.JoinRoomAsync("mesh");
        await a.JoinRoomAsync("mesh");
        await b.JoinRoomAsync("mesh");

        await TestUtil.WaitFor(() => a.Network.Get(b.Id) is { IsRelayed: true } && b.Network.Get(a.Id) is { IsRelayed: true }, 30_000);
        Assert.True(a.Network.Get(b.Id)!.IsPostQuantum);
        Assert.True(b.Network.Get(a.Id)!.IsPostQuantum);
        await TestUtil.WaitFor(() => a.GetConnectionPaths() is { Total: 2, PostQuantum: 2 }, 10_000);
    }

    [Fact]
    public void Our_ml_kem_agrees_with_the_one_built_into_dotnet()
    {
        if (!MLKem.IsSupported) return;   // the operating system has none to compare with
        // Their key, our encapsulation.
        using (var theirs = MLKem.GenerateKey(MLKemAlgorithm.MLKem768))
        {
            var publicKey = theirs.ExportEncapsulationKey();
            Assert.Equal(Yaparr.Transport.MlKem.PublicKeyLength, publicKey.Length);
            var (ciphertext, secret) = Yaparr.Transport.MlKem.Encapsulate(publicKey);
            Assert.Equal(Yaparr.Transport.MlKem.CiphertextLength, ciphertext.Length);
            Assert.Equal(secret, theirs.Decapsulate(ciphertext));
        }
        // Our key, their encapsulation.
        var ours = Yaparr.Transport.MlKem.GenerateKey(out var key);
        using var their = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, key);
        their.Encapsulate(out var sent, out var shared);
        Assert.Equal(shared, Yaparr.Transport.MlKem.Decapsulate(ours, sent));
    }
}
