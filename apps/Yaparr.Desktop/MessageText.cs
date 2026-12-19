using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>The words of a message, selectable, with the names of the people it mentions standing out.</summary>
public sealed class MessageText : SelectableTextBlock
{
    public static readonly StyledProperty<string?> BodyProperty = AvaloniaProperty.Register<MessageText, string?>(nameof(Body));
    public static readonly StyledProperty<IReadOnlyList<string>?> MarksProperty = AvaloniaProperty.Register<MessageText, IReadOnlyList<string>?>(nameof(Marks));

    /// <summary>The pictures of custom emoji by name: a <c>:name:</c> in the words that has one is drawn as the picture, a line high.</summary>
    public static readonly StyledProperty<IReadOnlyDictionary<string, IImage>?> EmojiImagesProperty =
        AvaloniaProperty.Register<MessageText, IReadOnlyDictionary<string, IImage>?>(nameof(EmojiImages));

    public IReadOnlyDictionary<string, IImage>? EmojiImages { get => GetValue(EmojiImagesProperty); set => SetValue(EmojiImagesProperty, value); }

    public string? Body { get => GetValue(BodyProperty); set => SetValue(BodyProperty, value); }

    /// <summary>Pieces of the words to make stand out, for example "@Alice".</summary>
    public IReadOnlyList<string>? Marks { get => GetValue(MarksProperty); set => SetValue(MarksProperty, value); }

    /// <summary>A web address in the words was clicked (not while selecting words).</summary>
    public static readonly RoutedEvent<LinkClickedEventArgs> LinkClickedEvent = RoutedEvent.Register<MessageText, LinkClickedEventArgs>(nameof(LinkClicked), RoutingStrategies.Bubble);

    public event EventHandler<LinkClickedEventArgs>? LinkClicked { add => AddHandler(LinkClickedEvent, value); remove => RemoveHandler(LinkClickedEvent, value); }

    private IReadOnlyList<LinkPreview.Span> _links = Array.Empty<LinkPreview.Span>();

    // It looks and styles like any selectable text block.
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    // No menu of its own (a selectable text block has one with only Copy): a right click on the words opens the message's menu, which has Copy too.
    public MessageText() => ContextFlyout = null;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BodyProperty || change.Property == MarksProperty || change.Property == EmojiImagesProperty || change.Property == FontSizeProperty) Rebuild();
    }

    private readonly HashSet<int> _revealed = new();
    private string? _revealedFor;
    private readonly List<(int Start, int Length, int Id)> _spoilers = new();

    private static readonly IBrush HiddenBrush = new SolidColorBrush(Color.FromRgb(0x6B, 0x6B, 0x6B));
    private static readonly IBrush TintBrush = new SolidColorBrush(Color.FromArgb(0x33, 0x80, 0x80, 0x80));
    private static readonly IBrush QuoteInk = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");

    // A piece of the words with the look the formatting gave it; a spoiler not yet clicked is a bar the words cannot be read through.
    private static Run Styled(string text, FormattedRun f, bool hidden, bool underline = false)
    {
        var run = new Run(text);
        if (f.Style.HasFlag(TextStyle.Bold)) run.FontWeight = FontWeight.Bold;
        if (f.Style.HasFlag(TextStyle.Italic)) run.FontStyle = FontStyle.Italic;
        var decorations = new TextDecorationCollection();
        if (f.Style.HasFlag(TextStyle.Strike)) decorations.Add(new TextDecoration { Location = TextDecorationLocation.Strikethrough });
        if (underline) decorations.Add(new TextDecoration { Location = TextDecorationLocation.Underline });
        if (decorations.Count > 0) run.TextDecorations = decorations;
        if (f.IsCode) { run.FontFamily = Mono; run.Background = TintBrush; }
        if (f.Style.HasFlag(TextStyle.Quote)) { run.Foreground = QuoteInk; run.Background = TintBrush; }
        if (hidden) { run.Foreground = HiddenBrush; run.Background = HiddenBrush; }
        else if (f.Spoiler != 0) run.Background = TintBrush;
        return run;
    }

    private void Rebuild()
    {
        var body = Body ?? "";
        if (body != _revealedFor) { _revealed.Clear(); _revealedFor = body; }
        Inlines ??= new InlineCollection();
        Inlines.Clear();
        _spoilers.Clear();
        var links = new List<LinkPreview.Span>();
        int shown = 0; // where in the text as drawn: a picture of an emoji counts as one character
        foreach (var f in MessageFormat.Parse(body))
        {
            bool hidden = f.Spoiler != 0 && !_revealed.Contains(f.Spoiler);
            int start = shown;
            void Words(string text)
            {
                foreach (var (part, marked) in Split(text, Marks))
                {
                    if (marked)
                    {
                        var run = Styled(part, f, hidden);
                        run.FontWeight = FontWeight.Bold;
                        if (!hidden) run.Background = new SolidColorBrush(Color.FromArgb(0x55, 0x80, 0x80, 0x80));
                        Inlines.Add(run);
                        shown += part.Length;
                    }
                    else if (hidden || EmojiImages is not { Count: > 0 } images) { Inlines.Add(Styled(part, f, hidden)); shown += part.Length; }
                    else
                        // A custom emoji that has arrived is its picture, a little taller than the words; one that has not stays as the :name: it was written.
                        foreach (var (piece, name) in CustomEmojiRules.Pieces(part))
                        {
                            if (name != null && images.TryGetValue(name, out var picture))
                            {
                                Inlines.Add(new InlineUIContainer(new Image { Source = picture, Height = FontSize * 1.4, Stretch = Stretch.Uniform, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }));
                                shown += 1;
                            }
                            else { Inlines.Add(Styled(piece, f, false)); shown += piece.Length; }
                        }
                }
            }
            if (f.IsCode || hidden) { Inlines.Add(Styled(f.Text, f, hidden)); shown += f.Text.Length; }
            else
            {
                int at = 0;
                foreach (var link in LinkPreview.LinksIn(f.Text).Concat(SteamLink.In(f.Text)).OrderBy(l => l.Start))
                {
                    if (link.Start > at) Words(f.Text[at..link.Start]);
                    Inlines.Add(Styled(f.Text.Substring(link.Start, link.Length), f, false, underline: true));
                    links.Add(new LinkPreview.Span(shown, link.Length, link.Url));
                    shown += link.Length;
                    at = link.Start + link.Length;
                }
                if (at < f.Text.Length || at == 0) Words(f.Text[at..]);
            }
            if (f.Spoiler != 0) _spoilers.Add((start, shown - start, f.Spoiler));
        }
        _links = links;
    }

    // The spoiler under a point of the text, or 0.
    private int SpoilerAt(Point point)
    {
        if (_spoilers.Count == 0) return 0;
        var hit = TextLayout.HitTestPoint(point);
        if (!hit.IsInside) return 0;
        foreach (var (start, length, id) in _spoilers)
            if (hit.TextPosition >= start && hit.TextPosition < start + length) return id;
        return 0;
    }

    // The address under a point of the text, or null.
    private string? LinkAt(Point point)
    {
        if (_links.Count == 0) return null;
        var hit = TextLayout.HitTestPoint(point);
        if (!hit.IsInside) return null;
        int index = hit.TextPosition;
        foreach (var link in _links)
            if (index >= link.Start && index < link.Start + link.Length) return link.Url;
        return null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        Cursor = (_links.Count > 0 && LinkAt(at) != null) || (_spoilers.Count > 0 && SpoilerAt(at) != 0) ? new Cursor(StandardCursorType.Hand) : null;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left || SelectionStart != SelectionEnd) return;
        var at = e.GetPosition(this);
        if (LinkAt(at) is { } url) RaiseEvent(new LinkClickedEventArgs(LinkClickedEvent, this, url));
        else if (SpoilerAt(at) is var id and not 0 && _revealed.Add(id)) Rebuild();
    }

    /// <summary>Cuts the words at the marks. A mark counts where it is found, in any case; where two overlap the earlier one wins.</summary>
    internal static List<(string Text, bool Marked)> Split(string body, IReadOnlyList<string>? marks)
    {
        var parts = new List<(string, bool)>();
        int at = 0;
        while (at < body.Length)
        {
            int best = -1, length = 0;
            if (marks != null)
                foreach (var mark in marks)
                {
                    if (mark.Length < 2) continue;
                    int i = body.IndexOf(mark, at, StringComparison.OrdinalIgnoreCase);
                    if (i >= 0 && (best < 0 || i < best || (i == best && mark.Length > length))) { best = i; length = mark.Length; }
                }
            if (best < 0) { parts.Add((body[at..], false)); break; }
            if (best > at) parts.Add((body[at..best], false));
            parts.Add((body.Substring(best, length), true));
            at = best + length;
        }
        if (parts.Count == 0) parts.Add(("", false));
        return parts;
    }
}

/// <summary>Which address was clicked.</summary>
public sealed class LinkClickedEventArgs : RoutedEventArgs
{
    public LinkClickedEventArgs(RoutedEvent routedEvent, object source, string url) : base(routedEvent, source) => Url = url;

    public string Url { get; }
}
