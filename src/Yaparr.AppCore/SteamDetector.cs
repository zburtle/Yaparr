using System.Text.RegularExpressions;
using Yaparr.Chat;

namespace Yaparr.AppCore;

/// <summary>
/// Finds the Steam game being played right now by reading what the Steam client keeps on this computer: the id of the running game, and the game's name from the
/// <c>appmanifest_&lt;id&gt;.acf</c> file in the library it is installed in. It makes no network request and needs no Steam account, key or sign-in.
/// </summary>
public static partial class SteamDetector
{
    /// <summary>What the detector reads from the machine, so tests can supply it.</summary>
    public interface ISource
    {
        /// <summary>The id of the game Steam says is running, 0 for none; null when Steam is not installed or says nothing.</summary>
        long? RunningAppId();
        /// <summary>The folders Steam keeps its libraries in (each holds a <c>steamapps</c> folder).</summary>
        IEnumerable<string> LibraryFolders();
        string? ReadFile(string path);
    }

    /// <summary>The game being played, or null when none is (or Steam is not there). Never throws.</summary>
    public static GameActivity? Detect(ISource? source = null)
    {
        source ??= new LocalSource();
        try
        {
            if (source.RunningAppId() is not { } id || id <= 0) return null;
            // A game with no manifest here (a non-Steam shortcut, or Steam still setting it up): better to say nothing than a number.
            return NameOf(id, source) is { } name ? new GameActivity(name, id) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>The name of an installed Steam game, from its manifest; null when it is not installed here (or Steam is not). Never throws.</summary>
    public static string? NameOf(long appId, ISource? source = null)
    {
        source ??= new LocalSource();
        try
        {
            foreach (var lib in source.LibraryFolders())
                if (source.ReadFile(Path.Combine(lib, "steamapps", $"appmanifest_{appId}.acf")) is { } text && ManifestName(text) is { } name) return name;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>The <c>"name"</c> value of an app manifest, or null when it has none.</summary>
    public static string? ManifestName(string acf) => Value(acf, "name");

    /// <summary>The library folders listed in <c>libraryfolders.vdf</c>: every <c>"path"</c> value, with the doubled backslashes of the file undone.</summary>
    public static IEnumerable<string> LibraryPaths(string vdf) =>
        PairRegex().Matches(vdf).Where(m => m.Groups[1].Value == "path").Select(m => Unescape(m.Groups[2].Value)).Where(p => p.Length > 0);

    /// <summary>The <c>RunningAppID</c> in <c>registry.vdf</c> (Linux and macOS), or null when it is not there.</summary>
    public static long? RunningAppIdFromRegistry(string vdf) =>
        long.TryParse(Value(vdf, "RunningAppID"), out var id) ? id : null;

    private static string? Value(string text, string key)
    {
        foreach (Match m in PairRegex().Matches(text))
            if (string.Equals(m.Groups[1].Value, key, StringComparison.OrdinalIgnoreCase))
            {
                var v = Unescape(m.Groups[2].Value).Trim();
                return v.Length == 0 ? null : v;
            }
        return null;
    }

    private static string Unescape(string s) => s.Replace("\\\\", "\\").Replace("\\\"", "\"");

    [GeneratedRegex("\"((?:[^\"\\\\]|\\\\.)*)\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex PairRegex();

    private sealed class LocalSource : ISource
    {
        private readonly string? _root = FindRoot();

        public long? RunningAppId()
        {
            if (OperatingSystem.IsWindows()) return WindowsRunningAppId();
            if (_root == null) return null;
            // On Linux and macOS the client keeps it in registry.vdf, next to (or one level above) the steam folder.
            foreach (var file in RegistryFiles())
                if (ReadFile(file) is { } text && RunningAppIdFromRegistry(text) is { } id) return id;
            return null;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static long? WindowsRunningAppId()
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue("RunningAppID") is int n ? n : null;
        }

        private IEnumerable<string> RegistryFiles()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            yield return Path.Combine(home, ".steam", "registry.vdf");
            yield return Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".steam", "registry.vdf");   // the Flatpak build
            yield return Path.Combine(home, "Library", "Application Support", "Steam", "registry.vdf");
        }

        public IEnumerable<string> LibraryFolders()
        {
            if (_root == null) yield break;
            yield return _root;
            if (ReadFile(Path.Combine(_root, "steamapps", "libraryfolders.vdf")) is { } text)
                foreach (var p in LibraryPaths(text)) yield return p;
        }

        public string? ReadFile(string path)
        {
            try { return File.Exists(path) && new FileInfo(path).Length <= 4_000_000 ? File.ReadAllText(path) : null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static string? FindRoot()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var candidates = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                if (WindowsSteamPath() is { } p) candidates.Add(p);
                candidates.Add(@"C:\Program Files (x86)\Steam");
            }
            candidates.Add(Path.Combine(home, ".local", "share", "Steam"));
            candidates.Add(Path.Combine(home, ".steam", "steam"));
            candidates.Add(Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
            candidates.Add(Path.Combine(home, "Library", "Application Support", "Steam"));
            return candidates.FirstOrDefault(c => Directory.Exists(Path.Combine(c, "steamapps")));
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static string? WindowsSteamPath()
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue("SteamPath") as string is { Length: > 0 } s ? s.Replace('/', '\\') : null;
        }
    }
}
