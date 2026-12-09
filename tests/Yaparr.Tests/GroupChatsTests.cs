using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.Tests;

public class GroupChatsTests
{
    [Fact]
    public void A_new_group_chat_is_named_after_the_people_in_it()
    {
        Assert.Equal("Zach and Ana", GroupChats.NameFor("Zach", new[] { "Ana" }));
        Assert.Equal("Zach, Ana, Ben and Cy", GroupChats.NameFor("Zach", new[] { "Ana", "Ben", "Cy" }));
        Assert.True(GroupChats.NameFor("Zach", Enumerable.Range(0, 9).Select(i => "Somebody" + i).ToList()).Length <= RoomInvite.MaxName);
    }

    [Fact]
    public void Which_rooms_are_group_chats_is_kept_the_same_on_every_device()
    {
        var here = new AppSettings();
        Assert.True(GroupChats.Mark(here, "room1"));
        Assert.False(GroupChats.Mark(here, "room1"));
        var snapshot = SettingsSync.Snapshot(here);
        var there = new AppSettings();
        foreach (var (name, value) in snapshot) SettingsSync.Apply(there, name, value);
        Assert.True(GroupChats.Is(there, "room1"));
        Assert.False(GroupChats.Is(there, "room2"));
        Assert.True(SettingsSync.Apply(there, snapshot.Keys.Single(k => k.Contains("room1")), null));
        Assert.False(GroupChats.Is(there, "room1"));
    }
}
