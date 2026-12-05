using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;
using Yaparr.Identity;

namespace Yaparr.Tests;

[Trait(TestTraits.Category, TestTraits.Integration)]
public class PersonSecurityTests
{
    private static async Task Meet(ChatNode a, ChatNode b)
    {
        var ra = await a.JoinRoomAsync("lobby");
        var rb = await b.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 1 && rb.Members.Count == 1);
        await TestUtil.WaitFor(() => a.GetSecurityCode(b.AccountId) != null && b.GetSecurityCode(a.AccountId) != null);
    }

    [Fact]
    public async Task Both_sides_see_the_same_code_and_one_side_marking_it_does_not_mark_the_other()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        Assert.Equal(PersonSecurity.Unknown, alice.GetPersonSecurity(bob.AccountId));
        Assert.Null(alice.GetSecurityCode(bob.AccountId));
        await Meet(alice, bob);

        var code = alice.GetSecurityCode(bob.AccountId)!;
        Assert.Matches(@"^\d{5}( \d{5}){5}$", code);
        Assert.Equal(code, bob.GetSecurityCode(alice.AccountId));
        Assert.Equal(PersonSecurity.Remembered, alice.GetPersonSecurity(bob.AccountId));

        Assert.True(alice.SetPersonVerified(bob.AccountId, code, true));
        Assert.Equal(PersonSecurity.Verified, alice.GetPersonSecurity(bob.AccountId));
        Assert.Equal(PersonSecurity.Remembered, bob.GetPersonSecurity(alice.AccountId));

        Assert.True(alice.SetPersonVerified(bob.AccountId, code, false));
        Assert.Equal(PersonSecurity.Remembered, alice.GetPersonSecurity(bob.AccountId));
    }

    [Fact]
    public async Task A_code_that_is_no_longer_the_current_one_marks_nothing()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        await Meet(alice, bob);

        Assert.False(alice.SetPersonVerified(bob.AccountId, "00000 00000 00000 00000 00000 00000", true));
        Assert.Equal(PersonSecurity.Remembered, alice.GetPersonSecurity(bob.AccountId));
    }

    [Fact]
    public async Task Different_people_have_different_codes_and_there_is_none_for_yourself()
    {
        var hub = new InMemoryDiscoveryHub();
        using var alice = TestUtil.NewNode(hub, "alice");
        using var bob = TestUtil.NewNode(hub, "bob");
        using var carol = TestUtil.NewNode(hub, "carol");
        var ra = await alice.JoinRoomAsync("lobby");
        await bob.JoinRoomAsync("lobby");
        await carol.JoinRoomAsync("lobby");
        await TestUtil.WaitFor(() => ra.Members.Count == 2);
        await TestUtil.WaitFor(() => alice.GetSecurityCode(bob.AccountId) != null && alice.GetSecurityCode(carol.AccountId) != null);

        Assert.NotEqual(alice.GetSecurityCode(bob.AccountId), alice.GetSecurityCode(carol.AccountId));
        Assert.Null(alice.GetSecurityCode(alice.AccountId));
    }

    [Fact]
    public void The_mark_goes_where_the_remembered_keys_go()
    {
        var entry = new AccountEntry("pqc:" + new string('a', 64), new string('b', 64), 1, false);
        Assert.True(ChatNode.IsCloudEntry(entry));
    }

    [Fact]
    public void Nothing_is_said_of_someone_whose_key_is_not_known()
    {
        Assert.Null(PersonSecurityText.Title(PersonSecurity.Unknown));
        foreach (var security in new[] { PersonSecurity.Remembered, PersonSecurity.Verified, PersonSecurity.Changed })
        {
            Assert.NotNull(PersonSecurityText.Title(security));
            Assert.NotNull(PersonSecurityText.Detail(security));
        }
    }
}
