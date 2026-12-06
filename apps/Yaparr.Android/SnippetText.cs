using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Yaparr.AppCore;

namespace Yaparr.AndroidApp;

/// <summary>Draws the runs of a search result's words in a TextBlock, with what matched in bold (<c>SnippetText.Parts</c>; the TextBlock's own Text is left alone).</summary>
public static class SnippetText
{
    public static readonly AttachedProperty<IReadOnlyList<SnippetPart>?> PartsProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, IReadOnlyList<SnippetPart>?>("Parts", typeof(SnippetText));

    static SnippetText() => PartsProperty.Changed.AddClassHandler<TextBlock>((block, e) =>
    {
        block.Inlines?.Clear();
        if (e.NewValue is not IReadOnlyList<SnippetPart> parts) return;
        block.Inlines ??= new InlineCollection();
        foreach (var part in parts)
            block.Inlines.Add(part.Match ? new Run(part.Text) { FontWeight = FontWeight.Bold } : new Run(part.Text));
    });

    public static IReadOnlyList<SnippetPart>? GetParts(TextBlock block) => block.GetValue(PartsProperty);
    public static void SetParts(TextBlock block, IReadOnlyList<SnippetPart>? value) => block.SetValue(PartsProperty, value);
}
