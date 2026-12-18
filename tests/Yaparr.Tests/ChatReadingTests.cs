using Yaparr.Desktop;

namespace Yaparr.Tests;

// Runs of messages from one person, the "New messages" line, moving between chats with the keyboard and the list of shortcuts.
public class ChatReadingTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static ConversationVm Chat() => new("Ana", isRoom: false, _ => Task.FromResult(""));

    private static MessageVm From(string who, int minutes, bool mine = false) =>
        new(Noon.AddMinutes(minutes), who, $"from {who} at {minutes}", isMine: mine, id: Guid.NewGuid().ToString()) { Account = who };

    [Fact]
    public void Messages_from_one_person_a_few_minutes_apart_are_one_run()
    {
        var chat = Chat();
        chat.Add(From("ana", 0));
        chat.Add(From("ana", 2));
        chat.Add(From("ana", 20));   // too long after: a new run
        chat.Add(From("bo", 21));
        chat.Add(From("me", 22, mine: true));
        chat.Add(From("me", 23, mine: true));

        Assert.Equal(new[] { false, true, false, false, false, true }, chat.Messages.Select(m => m.ContinuesRun));
        Assert.Equal(new[] { true, false, true, true, false, false }, chat.Messages.Select(m => m.ShowSender));
    }

    [Fact]
    public void A_message_put_in_between_splits_or_joins_the_run()
    {
        var chat = Chat();
        chat.Add(From("ana", 0));
        chat.Add(From("ana", 4));
        Assert.True(chat.Messages[1].ContinuesRun);

        chat.Add(From("bo", 2));   // arrives late, goes between them
        Assert.False(chat.Messages[1].ContinuesRun);
        Assert.False(chat.Messages[2].ContinuesRun);
    }

    [Fact]
    public void The_new_messages_line_goes_above_the_first_unread_message_from_others()
    {
        var chat = Chat();
        chat.Add(From("ana", 0));
        chat.Add(From("ana", 1));
        chat.Add(From("me", 2, mine: true));
        chat.Add(From("ana", 3));
        chat.NoteUnread(null);
        chat.NoteUnread(null);   // ana's two last messages (yours do not count)

        chat.Opened();

        Assert.Same(chat.Messages[1], chat.NewLine);
        Assert.True(chat.Messages[1].ShowNewLine);
        Assert.False(chat.Messages[1].ContinuesRun);   // the line starts a new run, so her name shows under it
        Assert.Equal(0, chat.Unread);

        chat.Opened();   // opened again with nothing unread: the line goes
        Assert.Null(chat.NewLine);
        Assert.False(chat.Messages[1].ShowNewLine);
        Assert.True(chat.Messages[1].ContinuesRun);
    }

    [Fact]
    public void More_unread_than_shown_puts_the_line_above_the_first_message()
    {
        var chat = Chat();
        chat.Add(From("ana", 0));
        chat.MarkNewFrom(5);
        Assert.Same(chat.Messages[0], chat.NewLine);
    }

    [Fact]
    public void Alt_up_and_down_go_through_the_sidebar_in_order_and_stop_at_the_ends()
    {
        var order = new[] { "a", "b", "c" };
        Assert.Equal("b", MainWindow.NextIn(order, "a", 1, false, _ => false));
        Assert.Null(MainWindow.NextIn(order, "c", 1, false, _ => false));
        Assert.Null(MainWindow.NextIn(order, "a", -1, false, _ => false));
        Assert.Equal("a", MainWindow.NextIn(order, null, 1, false, _ => false));
        Assert.Equal("c", MainWindow.NextIn(order, null, -1, false, _ => false));
    }

    [Fact]
    public void With_shift_they_go_to_the_next_unread_one_round_the_end()
    {
        var order = new[] { "a", "b", "c", "d" };
        var unread = new HashSet<string> { "a", "c" };
        Assert.Equal("c", MainWindow.NextIn(order, "a", 1, true, unread.Contains));
        Assert.Equal("a", MainWindow.NextIn(order, "c", 1, true, unread.Contains));
        Assert.Equal("c", MainWindow.NextIn(order, "a", -1, true, unread.Contains));
        Assert.Equal("a", MainWindow.NextIn(order, null, 1, true, unread.Contains));
        Assert.Null(MainWindow.NextIn(order, "a", 1, true, s => s == "a"));   // only the open one is unread
    }

    [Fact]
    public void The_shortcuts_list_has_each_shortcut_once()
    {
        var keys = KeyboardShortcuts.All.Select(s => s.Keys).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Contains(PrimaryKey.Text("Ctrl+K"), keys);
        Assert.Contains(PrimaryKey.Text("Ctrl+Shift+D"), keys);
        Assert.Contains(PrimaryKey.Text("Ctrl+/"), keys);
    }

    // In ChatReadingTests, not a class of its own: the compact layout is one setting for the whole window (static), and the tests of one class do not
    // run at the same time, so the runs above never see it turned on.
    [Fact]
    public void Compact_messages_put_yours_on_the_left_under_your_name_with_the_time_beside_it()
    {
        var chat = Chat();
        chat.Add(From("me", 0, mine: true));
        chat.Add(From("me", 1, mine: true));
        var first = chat.Messages[0];
        Assert.Equal(Avalonia.Controls.Dock.Right, first.BubbleDock);
        Assert.False(first.ShowSender);
        Assert.True(first.ShowBubbleTime);
        try
        {
            MessageVm.Compact = true;
            Assert.Equal(Avalonia.Controls.Dock.Left, first.BubbleDock);
            Assert.True(first.ShowSender);
            Assert.False(first.ShowBubbleTime);          // beside the name instead
            Assert.True(first.ShowHeaderTime);
            Assert.False(chat.Messages[1].ShowSender);    // the run goes on: no name, so the time stays under the words
            Assert.True(chat.Messages[1].ShowBubbleTime);
        }
        finally { MessageVm.Compact = false; }
    }
}
