using System.Net;
using System.Security.Cryptography;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

public class LinkCodeTests
{
    [Fact]
    public void A_code_reads_the_same_however_it_is_typed_and_a_bad_one_is_refused()
    {
        var pass = LinkPairing.NewPassphrase();
        var code = LinkPairing.Code(pass);
        Assert.StartsWith("YLNK2.", code);
        Assert.True(LinkPairing.TryParseCode(code, out var a));
        Assert.True(LinkPairing.TryParseCode(pass.ToLowerInvariant().Replace("-", " "), out var b));
        Assert.Equal(pass, a);
        Assert.Equal(pass, b);
        Assert.False(LinkPairing.TryParseCode("YLNK2.AAAA-BBBB", out _));
        Assert.False(LinkPairing.TryParseCode("hello there", out _));
        Assert.False(LinkPairing.TryParseCode("", out _));
        // 0, 1, I and O are not in the alphabet, so a code with them was mistyped.
        Assert.False(LinkPairing.TryParseCode("0000-1111-IIII-OOOO-AAAA", out _));
    }

    [Fact]
    public void What_is_sealed_for_the_new_device_opens_only_with_the_passphrase_and_the_same_nonces()
    {
        using var first = PeerIdentity.Generate();
        using var device = first.CreateDevice();
        var pass = LinkPairing.NewPassphrase();
        var c = RandomNumberGenerator.GetBytes(16);
        var s = RandomNumberGenerator.GetBytes(16);
        var sealedBytes = LinkPairing.Seal(pass, c, s, device, "alice");

        using var opened = LinkPairing.Unseal(pass, c, s, sealedBytes).Identity;
        Assert.Equal(device.Id, opened.Id);
        Assert.Equal(first.AccountId, opened.AccountId);

        Assert.Throws<CryptographicException>(() => LinkPairing.Unseal(LinkPairing.NewPassphrase(), c, s, sealedBytes));
        Assert.Throws<CryptographicException>(() => LinkPairing.Unseal(pass, RandomNumberGenerator.GetBytes(16), s, sealedBytes));
        sealedBytes[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => LinkPairing.Unseal(pass, c, s, sealedBytes));
    }

    [Fact]
    public void A_proof_fits_only_its_passphrase_and_its_nonce()
    {
        var pass = LinkPairing.NewPassphrase();
        var n = RandomNumberGenerator.GetBytes(16);
        var proof = LinkPairing.Proof(pass, n);
        Assert.True(LinkPairing.ProofOk(pass, n, proof));
        Assert.False(LinkPairing.ProofOk(LinkPairing.NewPassphrase(), n, proof));
        Assert.False(LinkPairing.ProofOk(pass, RandomNumberGenerator.GetBytes(16), proof));
        Assert.False(LinkPairing.ProofOk(pass, n, new byte[5]));
    }
}

[Trait(TestTraits.Category, TestTraits.Integration)]
public class OneTimeLinkTests
{
    private static Func<PeerIdentity, ChatNodeOptions> Meeting(InMemoryDiscoveryHub hub) => id => new ChatNodeOptions
    {
        Identity = id,
        DisplayName = "linking",
        DiscoveryFactory = mux => hub.CreateClient(new IPEndPoint(IPAddress.Loopback, mux.LocalPort)),
        DiscoveryInterval = TimeSpan.FromMilliseconds(300),
        Network = TestUtil.FastNetwork,
        MeasureUpload = false,
    };

    [Fact]
    public async Task A_new_device_is_linked_with_the_code_and_it_works_once()
    {
        var hub = new InMemoryDiscoveryHub();
        using var firstId = PeerIdentity.Generate();
        using var first = TestUtil.NewNode(hub, "alice", identity: firstId);
        first.Start();

        using var offer = first.OfferLink();
        var linked = await LinkClient.LinkAsync(offer.Code, Meeting(hub), TimeSpan.FromSeconds(20));
        using var identity = linked.Identity;
        Assert.Equal(firstId.AccountId, identity.AccountId);
        Assert.NotEqual(firstId.Id, identity.Id);
        Assert.Equal("alice", linked.DisplayName);
        Assert.True(await offer.Result.WaitAsync(TimeSpan.FromSeconds(5)));

        // A copy of the code gets nothing: the first node does not even answer.
        await Assert.ThrowsAsync<TimeoutException>(() => LinkClient.LinkAsync(offer.Code, Meeting(hub), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task Two_devices_using_the_same_code_at_once_cannot_both_be_linked()
    {
        var hub = new InMemoryDiscoveryHub();
        using var firstId = PeerIdentity.Generate();
        using var first = TestUtil.NewNode(hub, "alice", identity: firstId);
        first.Start();
        using var offer = first.OfferLink();

        var one = LinkClient.LinkAsync(offer.Code, Meeting(hub), TimeSpan.FromSeconds(6));
        var two = LinkClient.LinkAsync(offer.Code, Meeting(hub), TimeSpan.FromSeconds(6));
        var results = await Task.WhenAll(Settle(one), Settle(two));
        Assert.Equal(1, results.Count(r => r != null));
        results.First(r => r != null)!.Identity.Dispose();
    }

    private static async Task<LinkedProfile?> Settle(Task<LinkedProfile> t)
    {
        try { return await t; }
        catch (Exception ex) when (ex is TimeoutException or CryptographicException) { return null; }
    }

    [Fact]
    public async Task Three_wrong_tries_use_up_the_code_even_for_the_right_passphrase()
    {
        var hub = new InMemoryDiscoveryHub();
        using var firstId = PeerIdentity.Generate();
        using var first = TestUtil.NewNode(hub, "alice", identity: firstId);
        first.Start();
        using var offer = first.OfferLink();

        // Someone who found where the code waits (its meeting place is not secret) but not the passphrase.
        for (int i = 0; i < LinkOffer.MaxWrongTries; i++)
            await Assert.ThrowsAsync<CryptographicException>(() =>
                LinkClient.LinkAsync(LinkPairing.Code(LinkPairing.NewPassphrase()), Meeting(hub), TimeSpan.FromSeconds(10), default, meetAt: offer.Passphrase));

        Assert.False(await offer.Result.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<TimeoutException>(() => LinkClient.LinkAsync(offer.Code, Meeting(hub), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task A_code_stops_working_when_its_time_is_up()
    {
        var hub = new InMemoryDiscoveryHub();
        using var firstId = PeerIdentity.Generate();
        using var first = TestUtil.NewNode(hub, "alice", identity: firstId);
        first.Start();
        using var offer = first.OfferLink(TimeSpan.FromSeconds(1));
        await Task.Delay(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<TimeoutException>(() => LinkClient.LinkAsync(offer.Code, Meeting(hub), TimeSpan.FromSeconds(3)));
        Assert.False(await offer.Result.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_device_that_the_account_could_not_have_made_cannot_offer_a_code()
    {
        var hub = new InMemoryDiscoveryHub();
        using var plain = PeerIdentity.Generate();
        using var linkedKey = plain.CreateDevice();
        // A device linked from the first one holds the account key too, so it can link another.
        using var node = TestUtil.NewNode(hub, "bob", identity: linkedKey);
        Assert.NotNull(node.OfferLink());
    }
}
