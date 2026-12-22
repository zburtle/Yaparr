using Xunit;
using Yaparr.Updates;

namespace Yaparr.Tests;

public class DesktopReleasesTests
{
    private static string Release(string tag, bool draft = false, bool prerelease = false) =>
        $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},"body":"notes","assets":[]}""";

    private static string List(params string[] releases) => "[" + string.Join(",", releases) + "]";

    private static string? TagOf(System.Text.Json.JsonElement? release) => release?.GetProperty("tag_name").GetString();

    [Fact]
    public void Each_platform_takes_only_its_own_newest_release()
    {
        var json = List(Release("macos-v1.3.0"), Release("linux-v1.2.5"), Release("android-v1.9.0"), Release("v1.2.0"), Release("linux-v1.2.4"), Release("v1.1.0"));
        var old = new Version(1, 0, 0);
        Assert.Equal("v1.2.0", TagOf(DesktopReleases.Newest(json, DesktopReleases.WindowsPrefix, old)));
        Assert.Equal("linux-v1.2.5", TagOf(DesktopReleases.Newest(json, DesktopReleases.LinuxPrefix, old)));
        Assert.Equal("macos-v1.3.0", TagOf(DesktopReleases.Newest(json, DesktopReleases.MacPrefix, old)));
    }

    [Fact]
    public void A_platform_with_no_release_of_its_own_gets_none()
    {
        var json = List(Release("v1.2.0"), Release("android-v1.9.0"));
        Assert.Null(DesktopReleases.Newest(json, DesktopReleases.LinuxPrefix, new Version(1, 0, 0)));
        Assert.Null(DesktopReleases.Newest(json, DesktopReleases.MacPrefix, new Version(1, 0, 0)));
    }

    [Fact]
    public void The_order_of_the_list_does_not_matter()
    {
        var json = List(Release("linux-v1.2.4"), Release("linux-v1.10.0"), Release("linux-v1.9.9"));
        Assert.Equal("linux-v1.10.0", TagOf(DesktopReleases.Newest(json, DesktopReleases.LinuxPrefix, new Version(1, 0, 0))));
    }

    [Fact]
    public void Nothing_is_offered_that_is_not_newer_a_draft_or_a_pre_release()
    {
        var json = List(Release("linux-v1.3.0", draft: true), Release("linux-v1.2.9", prerelease: true), Release("linux-v1.2.0"));
        Assert.Null(DesktopReleases.Newest(json, DesktopReleases.LinuxPrefix, new Version(1, 2, 0)));
        Assert.Equal("linux-v1.2.0", TagOf(DesktopReleases.Newest(json, DesktopReleases.LinuxPrefix, new Version(1, 1, 0))));
    }

    [Theory]
    [InlineData("v1.2.3", "v", true)]
    [InlineData("linux-v1.2.3", "linux-v", true)]
    [InlineData("macos-v1.2.3", "macos-v", true)]
    [InlineData("linux-v1.2.3", "v", false)]
    [InlineData("android-v1.2.3", "v", false)]
    [InlineData("v1.2.3", "linux-v", false)]
    [InlineData("vbanana", "v", false)]
    public void A_tag_belongs_to_the_platform_whose_prefix_it_has(string tag, string prefix, bool expected) =>
        Assert.Equal(expected, DesktopReleases.TryParseTag(tag, prefix, out _));

    [Fact]
    public void Answers_that_are_not_a_list_give_nothing()
    {
        Assert.Null(DesktopReleases.Newest("{}", DesktopReleases.WindowsPrefix, new Version(1, 0, 0)));
        Assert.Null(DesktopReleases.Newest("[1,\"x\",null,{}]", DesktopReleases.WindowsPrefix, new Version(1, 0, 0)));
    }
}
