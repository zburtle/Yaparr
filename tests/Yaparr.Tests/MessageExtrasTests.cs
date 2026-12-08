using Yaparr.Desktop;

namespace Yaparr.Tests;

// Folding long messages, forwarding a message, and the online dot of a direct chat.
public class MessageExtrasTests
{
    private static MessageVm Message(string text, bool mine = false, TimeSpan? disappear = null) =>
        new(DateTimeOffset.Now, "Ana", text, isMine: mine, id: Guid.NewGuid().ToString()) { DisappearAfter = disappear };

    [Fact]
    public void A_short_message_is_never_folded()
    {
        var m = Message("hello there");
        Assert.False(m.IsLong);
        Assert.Equal(0, m.BodyMaxLines);
    }

    [Fact]
    public void Many_lines_or_many_letters_are_folded_until_show_more()
    {
        var lines = Message(string.Join("\n", Enumerable.Range(1, MessageVm.FoldLines + 1)));
        var wall = Message(new string('a', MessageVm.FoldChars + 1));
        foreach (var m in new[] { lines, wall })
        {
            Assert.True(m.IsLong);
            Assert.Equal(MessageVm.FoldLines, m.BodyMaxLines);
            Assert.Equal("Show more", m.ShowMoreText);
            m.Expanded = true;
            Assert.Equal(0, m.BodyMaxLines);
            Assert.Equal("Show less", m.ShowMoreText);
        }
    }

    [Fact]
    public void Words_can_be_forwarded_with_whose_they_were()
    {
        var theirs = Message("see you at 8");
        Assert.True(MainWindow.CanForward(theirs));
        Assert.Equal("↪ Forwarded from Ana\nsee you at 8", MainWindow.ForwardedText(theirs));
        Assert.Equal("↪ Forwarded\nmine", MainWindow.ForwardedText(Message("mine", mine: true)));
    }

    [Fact]
    public void Someone_elses_disappearing_message_is_not_forwarded()
    {
        Assert.False(MainWindow.CanForward(Message("gone soon", disappear: TimeSpan.FromHours(1))));
        Assert.True(MainWindow.CanForward(Message("my own", mine: true, disappear: TimeSpan.FromHours(1))));
    }

    [Fact]
    public void Notices_and_empty_messages_are_not_forwarded()
    {
        Assert.False(MainWindow.CanForward(Message("")));
        var notice = new MessageVm(DateTimeOffset.Now, "", "Bo joined", isSystem: true);
        Assert.False(MainWindow.CanForward(notice));
    }

    [Fact]
    public void Forward_lists_what_was_typed_and_puts_where_you_are_last()
    {
        var chat = new ConversationVm("x", isRoom: false, _ => Task.FromResult(""));
        var all = new[]
        {
            new MainWindow.ForwardTarget(chat, null, null, "#general", "Gamers", 10, IsHere: true),
            new MainWindow.ForwardTarget(chat, null, null, "#clips", "Gamers", 5, IsHere: false),
            new MainWindow.ForwardTarget(chat, null, null, "Bo (direct)", "", 20, IsHere: false),
        };
        Assert.Equal(new[] { "Bo (direct)", "#clips", "#general" }, MainWindow.ForwardMatches(all, "").Select(t => t.Name));
        Assert.Equal(new[] { "#clips", "#general" }, MainWindow.ForwardMatches(all, "gamers").Select(t => t.Name));
        Assert.Equal(new[] { "#clips" }, MainWindow.ForwardMatches(all, "gam CLI").Select(t => t.Name));
    }

    [Fact]
    public void A_direct_chat_says_when_its_person_comes_and_goes()
    {
        var chat = new ConversationVm("Bo", isRoom: false, _ => Task.FromResult("")) { PeerId = "bo" };
        var raised = new List<string?>();
        chat.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        chat.IsOnline = true;
        chat.IsOnline = true;   // no change, nothing said
        chat.IsOnline = false;
        Assert.Equal(2, raised.Count(p => p == nameof(ConversationVm.IsOnline)));
    }
}
