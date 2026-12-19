using Yaparr.Desktop;
using Yaparr.Updates;

namespace Yaparr.Tests;

public class MacUpdateTests
{
    [Fact]
    public void The_app_is_found_from_the_folder_the_program_runs_in()
    {
        Assert.Equal("/Applications/Yaparr.app", Updater.MacBundleOf("/Applications/Yaparr.app/Contents/MacOS/"));
        Assert.Equal("/Users/a/Apps/Yaparr.app", Updater.MacBundleOf("/Users/a/Apps/Yaparr.app/Contents/MacOS"));
    }

    [Fact]
    public void A_copy_that_is_not_in_an_app_has_nothing_to_replace()
    {
        Assert.Null(Updater.MacBundleOf("/Users/a/src/Yaparr/apps/Yaparr.Desktop/bin/Debug/net10.0/"));
        Assert.Null(Updater.MacBundleOf("/Applications/Yaparr.app/Contents/Resources"));
    }

    [Fact]
    public void The_helper_checks_the_zip_unpacks_it_and_puts_the_old_app_back_if_the_swap_fails()
    {
        var script = UpdateVerifier.MacUpdateRunnerScript;
        Assert.DoesNotContain("\r", script);
        Assert.Contains("shasum -a 256", script);
        Assert.Contains("ditto -x -k", script);
        Assert.Contains("codesign --verify --deep --strict", script);
        Assert.Contains("mv \"$old\" \"$bundle\"", script);
        Assert.Contains("YAPARR_UPDATE_FAILED", script);
        Assert.Contains("YAPARR_RESTARTED", script);
    }
}
