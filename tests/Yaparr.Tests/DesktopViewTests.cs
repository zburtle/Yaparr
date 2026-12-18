using Avalonia;
using Yaparr.AppCore;
using Yaparr.Desktop;

namespace Yaparr.Tests;

// Text size, the picture viewer's zoom and arrows, marking as read by hand, and pinning a room or chat by dragging it among the pinned ones.
public class DesktopViewTests
{
    [Theory]
    [InlineData(1.0, 1, 1.1)]
    [InlineData(1.1, 1, 1.25)]
    [InlineData(1.5, 1, 1.5)]     // stays at the biggest
    [InlineData(1.0, -1, 0.9)]
    [InlineData(0.8, -1, 0.8)]    // and the smallest
    [InlineData(1.25, 0, 1.0)]    // Ctrl+0: the usual size
    [InlineData(1.17, 1, 1.25)]   // an odd saved value goes from the nearest size
    public void Text_size_goes_by_steps(double from, int step, double to) =>
        Assert.Equal(to, MainWindow.StepTextScale(from, step));

    [Theory]
    [InlineData(3.0, 1.5)]
    [InlineData(0.1, 0.8)]
    [InlineData(double.NaN, 1.0)]
    public void A_saved_text_size_is_brought_to_an_offered_one(double saved, double shown) =>
        Assert.Equal(shown, MainWindow.NearestTextScale(saved));

    [Fact]
    public void The_text_size_is_kept_in_the_settings()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { TextScale = 1.25, CompactMessages = true });
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!;
        Assert.Equal(1.25, back.TextScale);
        Assert.True(back.CompactMessages);
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{}")!;
        Assert.Equal(1.0, old.TextScale);
        Assert.False(old.CompactMessages);
    }

    [Fact]
    public void Zooming_keeps_the_point_under_the_pointer_where_it_is()
    {
        var at = new Point(300, 200);
        var (zoom, pan) = MainWindow.ZoomPictureAt(1, default, at, 2);
        Assert.Equal(2, zoom);
        // The point of the picture that was under the pointer is still there: picture point * zoom + pan.
        Assert.Equal(at.X, 300 * zoom + pan.X, 6);
        Assert.Equal(at.Y, 200 * zoom + pan.Y, 6);

        var again = MainWindow.ZoomPictureAt(zoom, pan, new Point(100, 50), 1.5);
        double px = (100 - pan.X) / zoom, py = (50 - pan.Y) / zoom;
        Assert.Equal(100, px * again.Zoom + again.Pan.X, 6);
        Assert.Equal(50, py * again.Zoom + again.Pan.Y, 6);
    }

    [Fact]
    public void Zoom_stays_between_the_fitted_size_and_eight_times()
    {
        Assert.Equal((1, default(Point)), MainWindow.ZoomPictureAt(2, new Point(-40, -30), new Point(10, 10), 0.25));
        Assert.Equal(MainWindow.MaxPictureZoom, MainWindow.ZoomPictureAt(6, default, default, 4).Zoom);
    }

    [Fact]
    public void The_picture_caption_says_where_it_is_and_what_to_do()
    {
        Assert.Equal("2 of 5 · Scroll to zoom · Esc to close", MainWindow.PictureCaptionFor(1, 5, 1));
        Assert.Equal("200% · drag to move · 0 to fit", MainWindow.PictureCaptionFor(-1, 0, 2));
        Assert.Equal("Scroll to zoom · Esc to close", MainWindow.PictureCaptionFor(0, 1, 1));   // the only one: no count
    }

    [Fact]
    public void Only_pictures_that_are_here_are_stepped_through()
    {
        var text = new MessageVm(DateTimeOffset.Now, "ana", "hello", isMine: false, id: "1");
        Assert.Empty(MainWindow.PicturesOf(new[] { text }));
    }

    [Fact]
    public void Marking_a_chat_read_clears_its_count_and_the_mention()
    {
        var chat = new ConversationVm("Ana", isRoom: false, _ => Task.FromResult(""));
        chat.NoteUnread(null);
        chat.NoteUnread(null, mentioned: true);
        Assert.True(chat.HasAnythingUnread);
        Assert.True(chat.Mentioned);

        chat.MarkAllRead();

        Assert.Equal(0, chat.Unread);
        Assert.False(chat.Mentioned);
        Assert.False(chat.HasAnythingUnread);
    }

    [Theory]
    [InlineData(5, 0)]     // above the middle of the first row: the top
    [InlineData(15, 1)]    // below it: under the first row
    [InlineData(25, 1)]
    [InlineData(35, 2)]
    [InlineData(99, 3)]    // below them all
    public void A_drop_goes_into_the_nearest_gap(double y, int gap)
    {
        var rows = new[] { (0.0, 20.0), (20.0, 20.0), (40.0, 20.0) };
        Assert.Equal(gap, MainWindow.GapAt(rows, y));
    }

    [Theory]
    [InlineData(0, 2, true)]
    [InlineData(2, 2, true)]    // just below the last pinned one
    [InlineData(3, 2, false)]   // further down: left as it was
    [InlineData(0, 0, true)]    // nothing pinned yet: the top pins it
    [InlineData(1, 0, false)]
    public void Only_a_drop_among_the_pinned_ones_pins(int gap, int pinned, bool pins) =>
        Assert.Equal(pins, MainWindow.PinsOnDrop(gap, pinned));

    [Fact]
    public void The_shortcuts_list_has_the_text_size_keys()
    {
        var keys = KeyboardShortcuts.All.Select(s => s.Keys).ToList();
        Assert.Contains(PrimaryKey.Text("Ctrl+= / Ctrl+-"), keys);
        Assert.Contains(PrimaryKey.Text("Ctrl+0"), keys);
    }
}
