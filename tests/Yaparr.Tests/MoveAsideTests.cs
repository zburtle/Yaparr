using Yaparr.AppCore;
using Yaparr.Identity;

namespace Yaparr.Tests;

// Files this computer cannot open any more: the folder can be set aside, and nothing in it is touched.
public sealed class MoveAsideTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yaparr-aside-" + Guid.NewGuid().ToString("N"));

    public MoveAsideTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void The_folder_is_moved_next_to_where_it_was_with_everything_in_it()
    {
        var data = Path.Combine(_root, "Yaparr");
        Directory.CreateDirectory(Path.Combine(data, "logs"));
        File.WriteAllText(Path.Combine(data, "identity.dat"), "sealed");
        File.WriteAllText(Path.Combine(data, "logs", "a.log"), "log");

        var moved = StartupFailure.MoveAside(data, new DateTime(2026, 12, 17, 9, 5, 7));

        Assert.Equal(data + ".unreadable-20261217-090507", moved);
        Assert.False(Directory.Exists(data));
        Assert.Equal("sealed", File.ReadAllText(Path.Combine(moved, "identity.dat")));
        Assert.Equal("log", File.ReadAllText(Path.Combine(moved, "logs", "a.log")));
    }

    [Fact]
    public void A_second_move_in_the_same_second_does_not_write_over_the_first()
    {
        var data = Path.Combine(_root, "Yaparr");
        var when = new DateTime(2026, 12, 17, 9, 5, 7);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "one"), "1");
        var first = StartupFailure.MoveAside(data, when);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "two"), "2");
        var second = StartupFailure.MoveAside(data + Path.DirectorySeparatorChar, when);

        Assert.NotEqual(first, second);
        Assert.True(File.Exists(Path.Combine(first, "one")));
        Assert.True(File.Exists(Path.Combine(second, "two")));
    }

    [Fact]
    public void The_folder_can_be_moved_once_the_lock_on_it_is_let_go_of()
    {
        // The lock that keeps a second copy out is a file inside the folder; Windows will not move a folder with an open file in it.
        var data = Path.Combine(_root, "Yaparr");
        var held = Yaparr.Desktop.ProfileLock.TryTake(data, out _)!;
        if (OperatingSystem.IsWindows()) Assert.ThrowsAny<IOException>(() => Directory.Move(data, data + ".try"));
        held.Dispose();

        Assert.True(Directory.Exists(StartupFailure.MoveAside(data)));
    }

    [Fact]
    public void Only_files_that_cannot_be_opened_offer_it()
    {
        Assert.True(StartupFailure.FilesCannotBeOpened(new SealedFilesUnreadableException()));
        Assert.True(StartupFailure.FilesCannotBeOpened(new AggregateException(new TypeInitializationException("x", new SealedFilesUnreadableException()))));
        Assert.False(StartupFailure.FilesCannotBeOpened(new IOException("disk full")));
        Assert.False(StartupFailure.FilesCannotBeOpened(new InvalidOperationException("odd")));
    }
}
