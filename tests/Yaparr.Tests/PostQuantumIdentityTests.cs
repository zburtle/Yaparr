using System.Security.Cryptography;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;
using Yaparr.Transport;

namespace Yaparr.Tests;

/// <summary>The ML-DSA key each account has beside its ECDSA one, proved on connections and remembered (docs/post-quantum-signatures.md, stage 1).</summary>
[Trait(TestTraits.Category, TestTraits.Integration)]
public class PostQuantumIdentityTests
{
    private static PostQuantumIdentity? Of(ChatNode at, ChatNode them) => at.ConnectedPeers.FirstOrDefault(p => p.Id == them.Id)?.PostQuantumIdentity;

    private static async Task Meet(ChatNode a, ChatNode b, string room = "mesh")
    {
        await a.JoinRoomAsync(room);
        await b.JoinRoomAsync(room);
        await TestUtil.WaitFor(() => a.ConnectedPeers.Any(p => p.Id == b.Id) && b.ConnectedPeers.Any(p => p.Id == a.Id), 15_000);
    }

    private static List<AccountEntry> Seeds(ChatNode node) => node.AccountEntries.Where(e => e.Key.StartsWith("pqs:") && !e.Deleted).ToList();
    private static List<AccountEntry> Remembered(ChatNode node, ChatNode of) => node.AccountEntries.Where(e => e.Key.StartsWith("pqt:" + of.AccountId.Value) && !e.Deleted).ToList();

    [Fact]
    public async Task Two_people_prove_their_keys_and_remember_each_other()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "a"); using var b = TestUtil.NewNode(hub, "b");
        await Meet(a, b);
        await TestUtil.WaitFor(() => Of(a, b) == PostQuantumIdentity.Verified && Of(b, a) == PostQuantumIdentity.Verified, 10_000);
        Assert.Single(Seeds(a));
        Assert.Single(Remembered(a, b));
        Assert.Single(Remembered(b, a));
        // Only the hash of their key is kept, and never their seed.
        Assert.Equal(64, Remembered(a, b)[0].Value!.Length);
        Assert.DoesNotContain(a.AccountEntries, e => e.Value == Seeds(b)[0].Value);
    }

    [Fact]
    public async Task An_older_version_is_left_unproven()
    {
        var hub = new InMemoryDiscoveryHub();
        using var a = TestUtil.NewNode(hub, "a");
        using var old = TestUtil.NewNode(hub, "old", network: new PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = false });
        await Meet(a, old);
        await Task.Delay(1000);
        Assert.Equal(PostQuantumIdentity.Unproven, Of(a, old));
        Assert.Equal(PostQuantumIdentity.Unproven, Of(old, a));
        Assert.Empty(Remembered(a, old));
    }

    [Fact]
    public async Task Someone_who_comes_back_with_another_key_is_noticed_until_trusted()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        var export = identity.Export();
        using var a = TestUtil.NewNode(hub, "a");
        var changed = new List<PeerId>();
        a.PostQuantumKeyChanged += p => { lock (changed) changed.Add(p.Id); };

        string firstKey;
        {
            using var b = TestUtil.NewNode(hub, "b", identity: PeerIdentity.Import(export));
            await Meet(a, b);
            await TestUtil.WaitFor(() => Of(a, b) == PostQuantumIdentity.Verified, 10_000);
            firstKey = Remembered(a, b).Single().Value!;
        }
        await TestUtil.WaitFor(() => a.ConnectedPeers.Count == 0, 20_000);

        // The same ECDSA identity with none of its account state: an old backup restored, or someone who has only that key.
        using var again = TestUtil.NewNode(hub, "b2", identity: PeerIdentity.Import(export));
        await Meet(a, again);
        // The notification comes a moment after the status says so (what was shown is saved in between).
        await TestUtil.WaitFor(() => { lock (changed) return Of(a, again) == PostQuantumIdentity.Changed && changed.Contains(again.Id); }, 15_000);
        Assert.Equal(firstKey, Remembered(a, again).Single().Value);

        Assert.True(a.TrustNewPostQuantumKey(again.Id));
        Assert.Equal(PostQuantumIdentity.Verified, Of(a, again));
        Assert.NotEqual(firstKey, Remembered(a, again).Single().Value);
        Assert.False(a.TrustNewPostQuantumKey(again.Id));
    }

    [Fact]
    public async Task The_key_survives_a_restart_and_goes_to_a_linked_device()
    {
        var hub = new InMemoryDiscoveryHub();
        var state = Path.Combine(Path.GetTempPath(), "yaparr-pq-" + Guid.NewGuid().ToString("N") + ".json");
        using var identity = PeerIdentity.Generate();
        var export = identity.Export();
        using var friend = TestUtil.NewNode(hub, "friend");
        try
        {
            string seed;
            IReadOnlyList<AccountEntry> entries;
            byte[] linked;
            {
                using var first = TestUtil.NewNode(hub, "me", identity: PeerIdentity.Import(export), accountStatePath: state);
                await Meet(friend, first);
                await TestUtil.WaitFor(() => Of(friend, first) == PostQuantumIdentity.Verified, 10_000);
                seed = Seeds(first).Single().Value!;
                entries = first.AccountEntries;
                using var device = PeerIdentity.Import(export).CreateDevice();
                linked = device.Export();
            }
            await TestUtil.WaitFor(() => friend.ConnectedPeers.Count == 0, 20_000);

            using (var restarted = TestUtil.NewNode(hub, "me", identity: PeerIdentity.Import(export), accountStatePath: state))
            {
                await Meet(friend, restarted);
                await TestUtil.WaitFor(() => Of(friend, restarted) == PostQuantumIdentity.Verified, 15_000);
                Assert.Equal(seed, Seeds(restarted).Single().Value);
            }
            await TestUtil.WaitFor(() => friend.ConnectedPeers.Count == 0, 20_000);

            // What linking hands over: the account entries, the seed among them.
            using var other = TestUtil.NewNode(hub, "phone", identity: PeerIdentity.Import(linked), accountEntries: entries);
            await Meet(friend, other);
            await TestUtil.WaitFor(() => Of(friend, other) == PostQuantumIdentity.Verified, 15_000);
            Assert.Equal(seed, Seeds(other).Single().Value);
        }
        finally { File.Delete(state); }
    }

    [Fact]
    public async Task A_second_key_proved_beside_a_remembered_one_is_remembered_too()
    {
        // Two of a person's devices each made a seed before they heard of each other.
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        var export = identity.Export();
        using var friend = TestUtil.NewNode(hub, "friend");
        AccountEntry first;
        {
            using var one = TestUtil.NewNode(hub, "me", identity: PeerIdentity.Import(export));
            await Meet(friend, one);
            await TestUtil.WaitFor(() => Of(friend, one) == PostQuantumIdentity.Verified, 10_000);
            first = Seeds(one).Single();
        }
        await TestUtil.WaitFor(() => friend.ConnectedPeers.Count == 0, 20_000);

        var other = new AccountEntry("pqs:" + new string('f', 24), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), first.Ts + 1);
        using var both = TestUtil.NewNode(hub, "me", identity: PeerIdentity.Import(export), accountEntries: new[] { first, other });
        await Meet(friend, both);
        await TestUtil.WaitFor(() => Of(friend, both) == PostQuantumIdentity.Verified && Remembered(friend, both).Count == 2, 15_000);
    }

    [Fact]
    public async Task The_seed_does_not_go_to_your_own_device_over_a_connection_without_post_quantum_keys()
    {
        var hub = new InMemoryDiscoveryHub();
        using var identity = PeerIdentity.Generate();
        var seed = new AccountEntry("pqs:" + new string('a', 24), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), 5);
        var note = new AccountEntry("setting:test", "1", 5);
        using var first = TestUtil.NewNode(hub, "pc", identity: PeerIdentity.Import(identity.Export()), accountEntries: new[] { seed, note });
        using var old = TestUtil.NewNode(hub, "old", identity: identity.CreateDevice(),
            network: new PeerNetworkOptions { HelloInterval = TimeSpan.FromMilliseconds(100), PostQuantum = false });
        await Meet(first, old);
        await TestUtil.WaitFor(() => old.AccountEntries.Any(e => e.Key == "setting:test"), 15_000);
        await Task.Delay(500);
        Assert.Empty(Seeds(old));
    }

    [Fact]
    public void Our_ml_dsa_agrees_with_the_one_built_into_dotnet()
    {
        var seed = MlDsa.NewSeed();
        var data = RandomNumberGenerator.GetBytes(200);
        var publicKey = MlDsa.PublicKey(seed);
        var signature = MlDsa.Sign(seed, data);
        Assert.Equal(MlDsa.PublicKeyLength, publicKey.Length);
        Assert.Equal(MlDsa.SignatureLength, signature.Length);
        Assert.True(MlDsa.Verify(publicKey, data, signature));
        data[0] ^= 1;
        Assert.False(MlDsa.Verify(publicKey, data, signature));
        Assert.False(MlDsa.Verify(publicKey[..10], data, signature));
        data[0] ^= 1;

#pragma warning disable SYSLIB5006   // .NET marks its ML-DSA as experimental
        if (!MLDsa.IsSupported) return;
        using var theirs = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa65, seed);
        Assert.Equal(publicKey, theirs.ExportMLDsaPublicKey());
        Assert.True(theirs.VerifyData(data, signature));
        Assert.True(MlDsa.Verify(publicKey, data, theirs.SignData(data)));
#pragma warning restore SYSLIB5006
    }
}
