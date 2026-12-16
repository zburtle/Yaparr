namespace Yaparr.Desktop;

/// <summary>
/// One running copy of Yaparr per data folder. The hand-over through <see cref="LinkChannel"/> only works once the first copy has opened its window and
/// started listening, so a second copy started a moment after the first (the same shortcut twice, or a start while the first is still loading or asking
/// for the app lock passphrase) ran as a second member with the same identity: the other members connected to one of the two, got no answers from the
/// other, and dropped and redialled for a minute. This is a lock on a file in the data folder, taken first thing and held until the process ends (the
/// system lets go of it even if the process crashes), so the second copy can tell at once.
/// </summary>
internal sealed class ProfileLock : IDisposable
{
    private readonly FileStream _file;

    private ProfileLock(FileStream file) => _file = file;

    /// <summary>The lock on the data folder, or null if another copy holds it. Null too when the folder cannot be used for a lock at all, so that a
    /// copy is never stopped from starting by a problem with the lock itself.</summary>
    public static ProfileLock? TryTake(string dataDirectory, out bool heldByAnother)
    {
        heldByAnother = false;
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var file = new FileStream(Path.Combine(dataDirectory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                FileOptions.None);
            return new ProfileLock(file);
        }
        catch (IOException) { heldByAnother = true; return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Waits for another copy to let go (the one that started this copy is still closing), for at most <paramref name="timeoutMs"/>.</summary>
    public static ProfileLock? Wait(string dataDirectory, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var taken = TryTake(dataDirectory, out var held);
            if (taken != null || !held || Environment.TickCount64 >= until) return taken;
            Thread.Sleep(100);
        }
    }

    public void Dispose() => _file.Dispose();
}
