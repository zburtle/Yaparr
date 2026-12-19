using Yaparr.AppCore;

namespace Yaparr.Tests;

public class SteamLinkTests
{
    [Theory]
    [InlineData("steam://joinlobby/620/109775241234567890/76561198000000000", SteamLink.Kind.JoinLobby)]
    [InlineData("steam://connect/203.0.113.7:27015", SteamLink.Kind.Connect)]
    [InlineData("steam://connect/play.example.org:27015/secret", SteamLink.Kind.Connect)]
    [InlineData("steam://run/620", SteamLink.Kind.Run)]
    [InlineData("steam://store/620", SteamLink.Kind.Store)]
    public void The_allowed_forms_are_recognised(string url, SteamLink.Kind kind) => Assert.Equal(kind, SteamLink.Classify(url));

    [Theory]
    [InlineData("steam://run/620//-console")]            // arguments for the game
    [InlineData("steam://run/620/")]
    [InlineData("steam://install/620")]
    [InlineData("steam://openurl/https://example.org")]
    [InlineData("steam://rungameid/620")]
    [InlineData("steam://connect/host:27015/pw?x=1")]
    [InlineData("steam://joinlobby/620/abc/1")]
    [InlineData("steam://store/620 and more")]
    [InlineData("https://example.org")]
    [InlineData("")]
    public void Everything_else_is_left_as_plain_text(string url) => Assert.Null(SteamLink.Classify(url));

    [Fact]
    public void Links_are_found_in_words_without_the_full_stop_after_them()
    {
        var text = "join me steam://joinlobby/620/1/2. or steam://run/620//-x";
        var found = SteamLink.In(text);
        Assert.Single(found);
        Assert.Equal("steam://joinlobby/620/1/2", found[0].Url);
        Assert.Equal(text.IndexOf("steam://joinlobby"), found[0].Start);
    }

    [Fact]
    public void The_question_names_the_game_when_it_is_installed()
    {
        Assert.Equal("Steam will open and start Portal 2.", SteamLink.Describe("steam://run/620", id => id == 620 ? "Portal 2" : null));
        Assert.Equal("Steam will open the store page of Steam game 7.", SteamLink.Describe("steam://store/7"));
        Assert.Contains("203.0.113.7:27015", SteamLink.Describe("steam://connect/203.0.113.7:27015"));
        Assert.Equal(620, SteamLink.AppId("steam://joinlobby/620/1/2"));
        Assert.Null(SteamLink.AppId("steam://connect/host"));
    }
}
