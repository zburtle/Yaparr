using System.Text.RegularExpressions;

namespace Yaparr.Tests;

// The rules in docs/styling.md that a search can check: the screens use the type and corner tokens and the theme's
// colours, not numbers and named colours. A failure names the file and line; fix it with a token, or, if it really
// is content (media, an avatar tint), add it to the short lists below and to the exceptions in the guide.
public class StylingRulesTests
{
    private static readonly string[] Apps = ["Yaparr.Desktop", "Yaparr.Android"];

    // Opaque colours that belong to the content, not the interface (a badge on video, the black behind a video).
    private static readonly string[] OpaqueAllowed = ["#1B1F24", "#FF0B0B0B"];

    // Files that draw over a picture or a video, where fixed colours are right.
    private static readonly string[] OnMediaFiles = ["ScreenViewControl.axaml", "SharePreviewView.cs", "MainWindow.JellyfinPlay.cs"];

    // Where the named fallback colour is the last resort of the theme look-up itself.
    private static readonly string[] FallbackFiles = ["AppTheme.cs", "Theme.cs", "Line.cs"];

    private static IEnumerable<(string File, int Line, string Text)> Lines(string pattern)
    {
        var root = Runner.RepoRoot() ?? throw new InvalidOperationException("The repository root was not found.");
        foreach (var app in Apps)
            foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "apps", app), pattern, SearchOption.TopDirectoryOnly))
            {
                var lines = File.ReadAllLines(path);
                for (var i = 0; i < lines.Length; i++) yield return (Path.GetFileName(path), i + 1, lines[i]);
            }
    }

    private static void NoneOf(IEnumerable<string> found, string what) =>
        Assert.True(!found.Any(), $"{what}, see docs/styling.md:\n" + string.Join("\n", found));

    [Fact]
    public void Font_sizes_in_markup_are_tokens_except_glyphs()
    {
        // 28 and up are the size of an emoji or an icon, not of text.
        var bad = Lines("*.axaml").Where(l => l.File != "App.axaml")
            .Where(l => Regex.Matches(l.Text, "FontSize(?:=\"|\" Value=\")([0-9.]+)\"").Any(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) < 28))
            .Select(l => $"{l.File}:{l.Line}  {l.Text.Trim()}");
        NoneOf(bad, "Use a FontXxx token for text sizes");
    }

    [Fact]
    public void Corners_in_markup_are_tokens_except_one_sided_ones()
    {
        // "24,24,0,0" (the top of a sheet) has no token; a single number always does.
        var bad = Lines("*.axaml").Where(l => l.File != "App.axaml")
            .Where(l => Regex.IsMatch(l.Text, "CornerRadius=\"[0-9.]+\""))
            .Select(l => $"{l.File}:{l.Line}  {l.Text.Trim()}");
        NoneOf(bad, "Use a RadiusXxx token for corners");
    }

    [Fact]
    public void Opaque_colours_in_markup_are_not_hard_coded()
    {
        // Tints with an alpha (a hairline, a scrim) are fine: they are not a theme colour. A solid hex colour is.
        var bad = Lines("*.axaml").Where(l => l.File != "App.axaml" && !OnMediaFiles.Contains(l.File))
            .SelectMany(l => Regex.Matches(l.Text, "\"(#[0-9A-Fa-f]{6}|#FF[0-9A-Fa-f]{6})\"").Select(m => (l, Hex: m.Groups[1].Value)))
            .Where(x => !OpaqueAllowed.Contains(x.Hex.ToUpperInvariant()))
            .Select(x => $"{x.l.File}:{x.l.Line}  {x.Hex}");
        NoneOf(bad, "Use a theme colour for solid colours");
    }

    [Fact]
    public void Code_does_not_use_named_colours_for_status()
    {
        var bad = Lines("*.cs").Where(l => !OnMediaFiles.Contains(l.File) && !FallbackFiles.Contains(l.File))
            .Where(l => Regex.IsMatch(l.Text, @"Brushes\.(Gray|DarkOrange|Orange|SeaGreen|Firebrick|Green|Red)\b") && !Regex.IsMatch(l.Text, "TryFindResource|TryGetResource"))
            .Select(l => $"{l.File}:{l.Line}  {l.Text.Trim()}");
        NoneOf(bad, "Use AppTheme.Brush or Theme.Brush for status colours");
    }
}
