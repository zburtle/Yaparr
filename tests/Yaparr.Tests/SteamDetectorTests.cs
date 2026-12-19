using Yaparr.AppCore;
using Yaparr.Chat;
using Yaparr.Discovery;

namespace Yaparr.Tests;

public class SteamDetectorTests
{
    private sealed class Fake(long? running, Dictionary<string, string> files, params string[] libs) : SteamDetector.ISource
    {
        public long? RunningAppId() => running;
        public IEnumerable<string> LibraryFolders() => libs;
        public string? ReadFile(string path) => files.GetValueOrDefault(path);
    }

    private const string Manifest = "\"AppState\"\n{\n\t\"appid\"\t\t\"620\"\n\t\"name\"\t\t\"Portal 2\"\n\t\"installdir\"\t\"Portal 2\"\n}";

    [Fact]
    public void Finds_the_name_in_the_library_the_game_is_installed_in()
    {
        var files = new Dictionary<string, string> { [Path.Combine("/b", "steamapps", "appmanifest_620.acf")] = Manifest };
        var game = SteamDetector.Detect(new Fake(620, files, "/a", "/b"));
        Assert.Equal(new GameActivity("Portal 2", 620), game);
    }

    [Fact]
    public void Says_nothing_when_no_game_runs_or_the_name_is_unknown()
    {
        Assert.Null(SteamDetector.Detect(new Fake(0, new(), "/a")));
        Assert.Null(SteamDetector.Detect(new Fake(null, new(), "/a")));
        Assert.Null(SteamDetector.Detect(new Fake(99, new(), "/a")));
    }

    [Fact]
    public void Reads_the_running_game_and_the_libraries_from_steams_files()
    {
        Assert.Equal(620, SteamDetector.RunningAppIdFromRegistry("\"Registry\"\n{\n\t\"HKCU\"\n\t{\n\t\t\"RunningAppID\"\t\t\"620\"\n\t}\n}"));
        Assert.Null(SteamDetector.RunningAppIdFromRegistry("\"Registry\" { }"));
        var vdf = "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\"\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"/mnt/games\"\n\t}\n}";
        Assert.Equal(new[] { @"C:\Program Files (x86)\Steam", "/mnt/games" }, SteamDetector.LibraryPaths(vdf));
    }

}
