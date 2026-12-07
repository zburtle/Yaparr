using System.IO;
using System.Text.Json;
using Velopack;
using Velopack.Sources;
using Yaparr.Updates;

namespace Yaparr.Desktop;

// Updating a copy that Velopack installed (docs/installer-and-updates.md). The release's package and Velopack's list of it are downloaded and checked
// against the signed manifest first, like the MSI. Only then are they handed to Velopack, from that private folder, and the copy Velopack keeps is checked
// once more. Velopack unpacks it while the app runs; the files are swapped once the app has closed, and it starts again.
public static partial class Updater
{
    /// <summary>
    /// Hands a downloaded and checked package to Velopack, which gets it ready to be applied. Returns what to apply (with <see cref="ApplyOnExit"/>).
    /// The package was downloaded by <see cref="DownloadAsync"/>, with <c>releases.win.json</c> beside it.
    /// </summary>
    public static async Task<VelopackAsset> PrepareVelopackAsync(UpdateInfo update, string package, CancellationToken ct = default)
    {
        if (update.Sha256 is not { } expected) throw new InvalidDataException("This update does not carry a valid Yaparr signature, so it was not installed.");
        var dir = Path.GetDirectoryName(package)!;
        var name = Path.GetFileName(package);

        // The list is signed, but it has to describe this package and nothing else, or Velopack could be pointed at something that was not checked.
        var listed = ListedPackages(await File.ReadAllBytesAsync(Path.Combine(dir, VelopackFeedName), ct));
        if (listed is not [var only] || !only.FileName.Equals(name, StringComparison.OrdinalIgnoreCase) || !only.Sha256.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The release's {VelopackFeedName} does not list exactly the package that was checked.");

        var manager = new UpdateManager(new SimpleFileSource(new DirectoryInfo(dir)));
        var found = await manager.CheckForUpdatesAsync().ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Velopack did not take Yaparr {update.Version} as newer than this version.");
        if (!found.TargetFullRelease.FileName.Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Velopack chose a different package from the one that was checked.");
        await manager.DownloadUpdatesAsync(found, _ => { }, ct).ConfigureAwait(false);

        // What Velopack applies is its own copy in its packages folder. Checked again, so that what is applied is still what was signed.
        if (VelopackRoot is { } root)
        {
            var kept = Path.Combine(root, "packages", found.TargetFullRelease.FileName);
            if (File.Exists(kept)) await UpdateVerifier.VerifyAsync(kept, expected, ct);
            else Log?.Invoke($"update: Velopack's copy was not at {kept}; it checks its copy against the list itself");
        }
        Log?.Invoke($"update: Yaparr {update.Version} is ready, and is applied when Yaparr restarts");
        return found.TargetFullRelease;
    }

    /// <summary>
    /// Starts Velopack's updater, which waits for this process to end (a minute at most), swaps the files and starts the app again, with no window.
    /// The caller then closes the app the usual way. Without this the update is still applied: Velopack does it the next time the app starts.
    /// </summary>
    public static void ApplyOnExit(VelopackAsset update)
    {
        Log?.Invoke($"update: applying Yaparr {update.Version} once Yaparr has closed");
        new UpdateManager(new SimpleFileSource(new DirectoryInfo(UpdateDirectory))).WaitExitThenApplyUpdates(update, silent: true, restart: true, restartArgs: []);
    }

    /// <summary>The folder Velopack installed into: the one above the app's <c>current</c> folder. Null when Velopack did not install this copy.</summary>
    public static string? VelopackRoot => IsVelopack ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) : null;

    internal sealed record ListedPackage(string FileName, string Sha256);

    /// <summary>The packages a <c>releases.win.json</c> lists, with their SHA-256; empty when it cannot be read.</summary>
    internal static IReadOnlyList<ListedPackage> ListedPackages(byte[] feed)
    {
        try
        {
            using var doc = JsonDocument.Parse(feed);
            if (!doc.RootElement.TryGetProperty("Assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return [];
            var list = new List<ListedPackage>();
            foreach (var asset in assets.EnumerateArray())
            {
                var file = asset.TryGetProperty("FileName", out var f) ? f.GetString() : null;
                var sha = asset.TryGetProperty("SHA256", out var h) ? h.GetString() : null;
                if (file == null || !UpdateVerifier.IsSha256(sha)) return [];
                list.Add(new ListedPackage(file, sha!));
            }
            return list;
        }
        catch (JsonException) { return []; }
    }
}
