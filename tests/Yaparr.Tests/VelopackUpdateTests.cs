using System.Text;
using Yaparr.Desktop;

namespace Yaparr.Tests;

// What a copy installed by Velopack checks before handing an update to Velopack, and where its yaparr:// links point.
public class VelopackUpdateTests
{
    private const string Sha = "E73EF3426800B4DF017F7B09E0AF3BCAF37336F62BE26B94ADE946174FD05815";

    private static byte[] Feed(string json) => Encoding.UTF8.GetBytes(json);

    [Fact]
    public void The_list_vpk_writes_is_read_with_each_package_and_its_SHA256()
    {
        // As vpk 1.2.161 writes it.
        var listed = Updater.ListedPackages(Feed($$"""{"Assets":[{"PackageId":"Yaparr.Desktop","Version":"9.9.1","Type":"Full","FileName":"Yaparr.Desktop-9.9.1-full.nupkg","SHA1":"107B3873CC1F050E2D120404F0FCA4235D4056F3","SHA256":"{{Sha}}","Size":66536806}]}"""));
        var only = Assert.Single(listed);
        Assert.Equal("Yaparr.Desktop-9.9.1-full.nupkg", only.FileName);
        Assert.Equal(Sha, only.Sha256);
    }

    [Fact]
    public void A_list_that_cannot_be_trusted_to_describe_a_package_reads_as_empty()
    {
        Assert.Empty(Updater.ListedPackages(Feed("not json")));
        Assert.Empty(Updater.ListedPackages(Feed("{}")));
        Assert.Empty(Updater.ListedPackages(Feed("""{"Assets":{}}""")));
        // A package without a SHA-256 (or with something else in its place) spoils the whole list.
        Assert.Empty(Updater.ListedPackages(Feed("""{"Assets":[{"FileName":"Yaparr.Desktop-9.9.1-full.nupkg","SHA1":"107B"}]}""")));
        Assert.Empty(Updater.ListedPackages(Feed("""{"Assets":[{"FileName":"Yaparr.Desktop-9.9.1-full.nupkg","SHA256":"abc"}]}""")));
    }

    [Fact]
    public void Every_package_is_listed_so_that_a_second_one_can_be_refused()
    {
        var listed = Updater.ListedPackages(Feed($$"""{"Assets":[{"FileName":"a-full.nupkg","SHA256":"{{Sha}}"},{"FileName":"b-delta.nupkg","SHA256":"{{Sha}}"}]}"""));
        Assert.Equal(2, listed.Count);
    }

    [Fact]
    public void Links_start_Velopack_launcher_when_there_is_one_and_the_app_in_current_otherwise()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "yaparr-links-" + Guid.NewGuid().ToString("N"));
        var app = Path.Combine(root, "current", "Yaparr.Desktop.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(app)!);
        try
        {
            Assert.Equal(app, VelopackHooks.LinkTarget(root, app));
            File.WriteAllBytes(Path.Combine(root, "Yaparr.Desktop.exe"), []);
            Assert.Equal(Path.Combine(root, "Yaparr.Desktop.exe"), VelopackHooks.LinkTarget(root, app));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Uninstalling_takes_away_only_links_that_start_this_install()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = @"C:\Users\someone\AppData\Local\Yaparr.Desktop";
        Assert.True(VelopackHooks.StartsInside($"\"{root}\\Yaparr.Desktop.exe\" \"%1\"", root));
        Assert.True(VelopackHooks.StartsInside($"\"{root}\\current\\Yaparr.Desktop.exe\" \"%1\"", root + "\\"));
        // The MSI's, and a folder whose name only begins the same way.
        Assert.False(VelopackHooks.StartsInside("\"C:\\Users\\someone\\AppData\\Local\\Programs\\Yaparr\\Yaparr.Desktop.exe\" \"%1\"", root));
        Assert.False(VelopackHooks.StartsInside($"\"{root}2\\Yaparr.Desktop.exe\" \"%1\"", root));
    }
}
