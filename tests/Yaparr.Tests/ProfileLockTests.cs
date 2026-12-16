using Yaparr.Desktop;

namespace Yaparr.Tests;

public class ProfileLockTests
{
    private static string NewFolder() => Path.Combine(Path.GetTempPath(), "yaparr-lock-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_second_copy_of_the_same_profile_cannot_take_the_lock_until_the_first_lets_go()
    {
        var folder = NewFolder();
        try
        {
            using var first = ProfileLock.TryTake(folder, out _);
            Assert.NotNull(first);
            Assert.Null(ProfileLock.TryTake(folder, out var held));
            Assert.True(held);
            first!.Dispose();
            using var again = ProfileLock.TryTake(folder, out _);
            Assert.NotNull(again);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    [Fact]
    public void Another_profile_is_not_held_by_the_first()
    {
        var a = NewFolder();
        var b = NewFolder();
        try
        {
            using var first = ProfileLock.TryTake(a, out _);
            using var second = ProfileLock.TryTake(b, out _);
            Assert.NotNull(first);
            Assert.NotNull(second);
        }
        finally { foreach (var f in new[] { a, b }) try { Directory.Delete(f, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task A_restarted_copy_waits_for_the_old_one_to_close_and_gives_up_after_the_time_allowed()
    {
        var folder = NewFolder();
        try
        {
            var old = ProfileLock.TryTake(folder, out _);
            Assert.NotNull(old);
            var closing = Task.Run(async () => { await Task.Delay(400); old!.Dispose(); });
            using var successor = ProfileLock.Wait(folder, 5000);
            await closing;
            Assert.NotNull(successor);

            var started = Environment.TickCount64;
            Assert.Null(ProfileLock.Wait(folder, 300));
            Assert.InRange(Environment.TickCount64 - started, 250, 3000);
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}
