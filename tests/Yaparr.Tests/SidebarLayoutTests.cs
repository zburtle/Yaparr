using Yaparr.AppCore;
using Yaparr.Desktop;

namespace Yaparr.Tests;

/// <summary>The desktop sidebar's width and folding, as kept in the settings.</summary>
public class SidebarLayoutTests
{
    [Theory]
    [InlineData(null, MainWindow.DefaultSidebarWidth)]   // nothing saved: the usual width
    [InlineData(300.0, 300.0)]
    [InlineData(100.0, MainWindow.MinSidebarWidth)]      // never narrower than the sidebar works at
    [InlineData(2000.0, MainWindow.MaxSidebarWidth)]     // nor wider
    public void The_saved_width_is_used_within_limits(double? saved, double expected) =>
        Assert.Equal(expected, MainWindow.SidebarWidthFor(saved));

    [Fact]
    public void The_width_and_folding_are_kept_and_settings_from_before_mean_the_usual_sidebar()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { SidebarWidth = 400, SidebarFolded = true });
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!;
        Assert.Equal(400, back.SidebarWidth);
        Assert.True(back.SidebarFolded);
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{}")!;
        Assert.Null(old.SidebarWidth);
        Assert.False(old.SidebarFolded);
    }
}
