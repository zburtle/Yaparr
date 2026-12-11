using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Identity;

namespace Yaparr.Tests;

public class FriendsTests
{
    private const string Ana = "aaaa", Ben = "bbbb";

    [Fact]
    public void A_request_and_its_answer_make_two_people_friends()
    {
        var mine = new AppSettings();
        var theirs = new AppSettings();

        var ask = Friends.Ask(mine, Ana);
        Assert.Equal(FriendMessageKind.Ask, ask!.Kind);
        Assert.Equal(FriendStates.Asked, Friends.StateOf(mine, Ana));

        Friends.Received(theirs, "me", ask.Kind, out var changed, out var isNew);
        Assert.True(changed);
        Assert.True(isNew);
        Assert.Equal(FriendStates.AskedYou, Friends.StateOf(theirs, "me"));
        Assert.Equal(1, Friends.WaitingCount(theirs));

        var yes = Friends.Ask(theirs, "me");
        Assert.Equal(FriendMessageKind.Accept, yes!.Kind);
        Assert.True(Friends.AreFriends(theirs, "me"));

        Friends.Received(mine, Ana, yes.Kind, out changed, out isNew);
        Assert.True(changed);
        Assert.False(isNew);
        Assert.True(Friends.AreFriends(mine, Ana));
        Assert.Equal(0, Friends.WaitingCount(theirs));
    }

    [Fact]
    public void Two_people_who_ask_each_other_at_once_are_friends()
    {
        var mine = new AppSettings();
        Friends.Ask(mine, Ana);
        Friends.Received(mine, Ana, FriendMessageKind.Ask, out var changed, out var isNew);
        Assert.True(changed);
        Assert.False(isNew);
        Assert.True(Friends.AreFriends(mine, Ana));
    }

    [Fact]
    public void Nobody_can_make_themselves_a_friend_by_saying_yes_first()
    {
        var mine = new AppSettings();
        Friends.Received(mine, Ana, FriendMessageKind.Accept, out var changed, out _);
        Assert.False(changed);
        Assert.Null(Friends.StateOf(mine, Ana));

        // nor does a yes turn a request they sent into a friendship that you have not agreed to
        Friends.Received(mine, Ana, FriendMessageKind.Ask, out _, out _);
        Friends.Received(mine, Ana, FriendMessageKind.Accept, out changed, out _);
        Assert.False(changed);
        Assert.Equal(FriendStates.AskedYou, Friends.StateOf(mine, Ana));
    }

    [Fact]
    public void Asking_twice_or_asking_a_friend_sends_nothing()
    {
        var mine = new AppSettings();
        Assert.NotNull(Friends.Ask(mine, Ana));
        Assert.Null(Friends.Ask(mine, Ana));
        mine.Friends[Ben] = FriendStates.Friends;
        Assert.Null(Friends.Ask(mine, Ben));
    }

    [Fact]
    public void A_request_that_came_again_is_not_new_and_declining_removes_it()
    {
        var mine = new AppSettings();
        Friends.Received(mine, Ana, FriendMessageKind.Ask, out _, out var isNew);
        Assert.True(isNew);
        Friends.Received(mine, Ana, FriendMessageKind.Ask, out var changed, out isNew);
        Assert.False(changed);
        Assert.False(isNew);
        Assert.True(Friends.Decline(mine, Ana));
        Assert.False(Friends.Decline(mine, Ana));
        Assert.Null(Friends.StateOf(mine, Ana));
    }

    [Fact]
    public void The_list_has_a_limit()
    {
        var mine = new AppSettings();
        for (int i = 0; i < Friends.Max; i++) mine.Friends["p" + i] = FriendStates.Friends;
        Assert.Null(Friends.Ask(mine, "one-more"));
        Friends.Received(mine, "another", FriendMessageKind.Ask, out var changed, out _);
        Assert.False(changed);
        Assert.False(Friends.Apply(mine, "third", FriendStates.Friends));
    }

    [Fact]
    public void Friends_are_the_same_on_every_device()
    {
        var here = new AppSettings();
        Friends.Ask(here, Ana);
        here.Friends[Ben] = FriendStates.Friends;
        var snapshot = SettingsSync.Snapshot(here);
        var there = new AppSettings();
        foreach (var (name, value) in snapshot) SettingsSync.Apply(there, name, value);
        Assert.Equal(FriendStates.Asked, Friends.StateOf(there, Ana));
        Assert.True(Friends.AreFriends(there, Ben));

        Assert.True(SettingsSync.Apply(there, "friend:" + Ben, null));
        Assert.False(Friends.AreFriends(there, Ben));
        Assert.False(SettingsSync.Apply(there, "friend:" + Ana, "something-newer"));   // a state this version does not know is not used
        Assert.Equal(FriendStates.Asked, Friends.StateOf(there, Ana));
    }

    [Fact]
    public void A_friend_message_is_recognised_only_in_a_direct_chat_and_only_when_it_is_one()
    {
        var text = new FriendMessage(FriendMessageKind.Ask).ToText();
        Assert.True(FriendMessage.TryParse(text, out var ask));
        Assert.Equal(FriendMessageKind.Ask, ask.Kind);
        Assert.True(FriendMessage.TryParse(new FriendMessage(FriendMessageKind.Accept).ToText(), out var yes));
        Assert.Equal(FriendMessageKind.Accept, yes.Kind);

        Assert.False(FriendMessage.TryParse("let's be friends", out _));
        Assert.False(FriendMessage.TryParse(text + "{", out _));
        Assert.False(FriendMessage.TryParse(text.Replace("ask", "marry"), out _));
        Assert.False(FriendMessage.TryParse(null, out _));
        Assert.False(FriendMessage.TryParse(text + new string('x', 200), out _));
    }

    [Fact]
    public void A_message_in_a_room_is_never_a_friend_request_but_one_in_a_direct_chat_is()
    {
        var text = new FriendMessage(FriendMessageKind.Ask).ToText();
        var from = new PeerInfo(new PeerId(new string('a', 64)), "Alex", null);
        var direct = new ChatMessage(from, null, "1", text, DateTimeOffset.UtcNow);
        var inRoom = new ChatMessage(from, "some-room", "2", text, DateTimeOffset.UtcNow);
        Assert.Equal(FriendMessageKind.Ask, direct.Friend!.Kind);
        Assert.Null(inRoom.Friend);
        Assert.Null(direct.Invite);
    }

    [Fact]
    public void What_a_request_says_reads_from_each_side()
    {
        Assert.Equal("Ana wants to be friends", Friends.Say(FriendMessageKind.Ask, mine: false, "Ana"));
        Assert.Equal("You asked to be friends", Friends.Say(FriendMessageKind.Ask, mine: true, "Ana"));
        Assert.Equal("Ana said yes: you are friends", Friends.Say(FriendMessageKind.Accept, mine: false, "Ana"));
        Assert.Equal("You said yes: you are friends", Friends.Say(FriendMessageKind.Accept, mine: true, "Ana"));
        Assert.Equal("Wants to be friends", Friends.Short(FriendMessageKind.Ask, mine: false));
    }

    [Fact]
    public void Taking_a_friend_off_the_list_takes_you_off_theirs()
    {
        var mine = new AppSettings();
        var theirs = new AppSettings();
        mine.Friends[Ana] = FriendStates.Friends;
        theirs.Friends["me"] = FriendStates.Friends;

        var message = Friends.Unfriend(mine, Ana);
        Assert.Equal(FriendMessageKind.Remove, message!.Kind);
        Assert.Null(Friends.StateOf(mine, Ana));

        Friends.Received(theirs, "me", message.Kind, out var changed, out var isNew);
        Assert.True(changed);
        Assert.False(isNew);
        Assert.Null(Friends.StateOf(theirs, "me"));
    }

    [Fact]
    public void Withdrawing_a_request_removes_it_from_their_list_but_declining_tells_nobody()
    {
        var mine = new AppSettings();
        var theirs = new AppSettings();
        var ask = Friends.Ask(mine, Ana)!;
        Friends.Received(theirs, "me", ask.Kind, out _, out _);
        Assert.Equal(FriendStates.AskedYou, Friends.StateOf(theirs, "me"));

        var withdraw = Friends.Unfriend(mine, Ana)!;
        Friends.Received(theirs, "me", withdraw.Kind, out var changed, out _);
        Assert.True(changed);
        Assert.Null(Friends.StateOf(theirs, "me"));

        Friends.Received(mine, Ben, FriendMessageKind.Ask, out _, out _);
        Assert.True(Friends.Decline(mine, Ben));
        Assert.Null(Friends.Unfriend(mine, Ben));   // nothing is left to tell them
    }

    [Fact]
    public void A_removal_changes_nothing_when_you_were_not_their_friend_or_when_you_asked_them()
    {
        var mine = new AppSettings();
        Friends.Received(mine, Ana, FriendMessageKind.Remove, out var changed, out _);
        Assert.False(changed);
        Friends.Ask(mine, Ben);
        Friends.Received(mine, Ben, FriendMessageKind.Remove, out changed, out _);
        Assert.False(changed);
        Assert.Equal(FriendStates.Asked, Friends.StateOf(mine, Ben));
        Assert.True(FriendMessage.TryParse(new FriendMessage(FriendMessageKind.Remove).ToText(), out var back));
        Assert.Equal(FriendMessageKind.Remove, back.Kind);
    }
}
