using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.Tests;

public class MessageSearchPlanTests
{
    private static readonly IReadOnlyList<SearchPlace> Places = new[]
    {
        SearchPlace.Room("r1", "Book club", new[] { (RoomChannels.DefaultText, "general"), ("c2", "plans") }),
        SearchPlace.Room("r2", "Bookshop", new[] { (RoomChannels.DefaultText, "general"), ("c3", "orders") }),
        SearchPlace.Chat("abc", "Ann"),
    };

    [Fact]
    public void An_empty_box_has_nothing_to_run()
    {
        var plan = MessageSearchPlan.Plan("  ", Places);
        Assert.Null(plan.Request);
        Assert.Null(plan.Problem);
    }

    [Fact]
    public void In_names_a_room_a_chat_or_a_channel()
    {
        Assert.Equal("r1", MessageSearchPlan.Plan("tea in:\"book club\"", Places).Request!.Scope);
        Assert.Equal("r2", MessageSearchPlan.Plan("tea in:bookshop", Places).Request!.Scope);        // whole name wins over a start
        Assert.Equal("d:abc", MessageSearchPlan.Plan("tea in:ann", Places).Request!.Scope);
        var channel = MessageSearchPlan.Plan("tea in:#orders", Places).Request!;
        Assert.Equal(("r2", "c3"), (channel.Scope, channel.Channel));
        var request = MessageSearchPlan.Plan("tea from:bob in:plans", Places, 20, 40).Request!;
        Assert.Equal(("tea", "bob", null), (request.Query.Text, request.Query.From, request.Query.In));
        Assert.Equal((20, 40), (request.Limit, request.Skip));
        Assert.Null(MessageSearchPlan.Plan("tea", Places).Request!.Scope);
    }

    [Fact]
    public void A_name_that_fits_none_or_many_is_a_problem_not_a_guess()
    {
        Assert.Contains("More than one", MessageSearchPlan.Plan("tea in:book", Places).Problem);
        Assert.Contains("More than one", MessageSearchPlan.Plan("tea in:general", Places).Problem);
        Assert.Contains("No room", MessageSearchPlan.Plan("tea in:nowhere", Places).Problem);
        Assert.Null(MessageSearchPlan.Plan("tea in:nowhere", Places).Request);
    }

    [Fact]
    public void Rows_say_where_who_and_when_without_the_marks()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        var hit = new SearchHit("r1", "c2", "k", "id", "Bea", now.ToUnixTimeMilliseconds(), "full", $"…a {SearchHit.MatchStart}cup{SearchHit.MatchEnd} of\n tea…");
        var row = MessageSearchPlan.Rows(new[] { hit }, Places, now).Single();
        Assert.Equal("Book club · #plans", row.Where);
        Assert.Equal("Bea", row.Sender);
        Assert.Equal("…a cup of tea…", row.Snippet);
        Assert.Equal(new[] { ("…a ", false), ("cup", true), (" of tea…", false) }, row.Parts.Select(p => (p.Text, p.Match)));
        Assert.Equal(row.Snippet, string.Concat(row.Parts.Select(p => p.Text)));
        Assert.Equal("Ann", MessageSearchPlan.Rows(new[] { hit with { Scope = "d:abc", Channel = null } }, Places, now).Single().Where);
        Assert.Equal("A room", MessageSearchPlan.Rows(new[] { hit with { Scope = "gone", Channel = null } }, Places, now).Single().Where);
    }

    [Fact]
    public void Parts_tell_matches_apart_and_ignore_marks_with_no_partner()
    {
        var (s, e) = (SearchHit.MatchStart, SearchHit.MatchEnd);
        Assert.Equal(new[] { ("tea", true), (" and ", false), ("tea", true) }, MessageSearchPlan.Parts($"{s}tea{e} and {s}tea{e}").Select(p => (p.Text, p.Match)));
        Assert.Equal(new[] { ("plain", false) }, MessageSearchPlan.Parts("plain").Select(p => (p.Text, p.Match)));
        Assert.Equal(new[] { ("a b", false) }, MessageSearchPlan.Parts($"a {e}b{s}").Select(p => (p.Text, p.Match)).Take(1));
        Assert.Empty(MessageSearchPlan.Parts(""));
    }
}
