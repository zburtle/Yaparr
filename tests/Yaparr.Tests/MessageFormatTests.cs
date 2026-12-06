using Yaparr.AppCore;

namespace Yaparr.Tests;

public sealed class MessageFormatTests
{
    private static string Show(string text) =>
        string.Join("|", MessageFormat.Parse(text).Select(r =>
            (r.Spoiler != 0 ? "S" + r.Spoiler + ":" : "") + (r.Style == TextStyle.None ? "" : r.Style.ToString().Replace(", ", "+") + ":") + r.Text.Replace("\n", "\\n")));

    [Theory]
    [InlineData("hello world", "hello world")]
    [InlineData("", "")]
    [InlineData("a **b** c", "a |Bold:b| c")]
    [InlineData("a *b* c", "a |Italic:b| c")]
    [InlineData("***b***", "Bold+Italic:b")]
    [InlineData("~~gone~~", "Strike:gone")]
    [InlineData("use `**x**` here", "use |Code:**x**| here")]
    [InlineData("**bold *and italic* too**", "Bold:bold |Bold+Italic:and italic|Bold: too")]
    [InlineData("*a **b** c*", "Italic:a |Bold+Italic:b|Italic: c")]
    [InlineData("see ||it|| ok", "see |S1:it| ok")]
    [InlineData("||a|| ||b||", "S1:a| |S2:b")]
    [InlineData("||**x**||", "S1:Bold:x")]
    public void Marks_format_what_they_enclose(string text, string expected) => Assert.Equal(expected, Show(text));

    [Theory]
    [InlineData("2 * 3 * 4")]
    [InlineData("**not closed")]
    [InlineData("* a*")]
    [InlineData("**** x ****")]
    [InlineData("a || b")]
    [InlineData("~~ x ~~")]
    [InlineData("`open")]
    [InlineData("| a | b |")]
    [InlineData("a > b")]
    [InlineData(">no space")]
    [InlineData("****")]
    public void Marks_that_do_not_pair_up_stay_as_typed(string text) => Assert.Equal(text, string.Concat(MessageFormat.Parse(text).Select(r => r.Text)));

    [Fact]
    public void Quote_lines_are_found_and_merged()
    {
        Assert.Equal("Quote:one\\ntwo|\\nafter", Show("> one\n> two\nafter"));
        Assert.Equal("before\\n|Bold+Quote:x", Show("before\n> **x**"));
    }

    [Fact]
    public void A_fenced_block_is_shown_as_it_is()
    {
        Assert.Equal("a\\n|Code+Block:**x**\\n> y|\\nb", Show("a\n```cs\n**x**\n> y\n```\nb"));
    }

    [Fact]
    public void A_fence_that_is_not_closed_is_only_words()
    {
        Assert.DoesNotContain(MessageFormat.Parse("```\nx **y**"), r => r.Style.HasFlag(TextStyle.Block));
        Assert.StartsWith("```\nx ", string.Concat(MessageFormat.Parse("```\nx **y**").Select(r => r.Text)));
    }

    [Fact]
    public void Windows_line_ends_are_the_same_as_new_lines() => Assert.Equal(Show("a\n> b"), Show("a\r\n> b"));

    [Fact]
    public void Plain_drops_the_marks_and_hides_spoilers()
    {
        Assert.Equal("a bold [spoiler] and [spoiler] x", MessageFormat.Plain("a **bold** ||secret|| and ||*also* secret|| x"));
        Assert.Equal("quoted", MessageFormat.Plain("> quoted"));
    }

    [Fact]
    public void Nothing_in_it_can_throw()
    {
        var rng = new Random(428);
        const string alphabet = "*~|`> \n a\\";
        for (int n = 0; n < 5000; n++)
        {
            var s = new string(Enumerable.Range(0, rng.Next(0, 30)).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray());
            var runs = MessageFormat.Parse(s);
            Assert.NotEmpty(runs);
            MessageFormat.Plain(s);
        }
    }
}
