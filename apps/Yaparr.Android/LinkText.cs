using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Yaparr.AppCore;
using Yaparr.Chat;

namespace Yaparr.AndroidApp;

/// <summary>The words of a message, with each web address underlined and tappable.</summary>
public sealed class LinkText : TextBlock
{
    public static readonly StyledProperty<string?> BodyProperty = AvaloniaProperty.Register<LinkText, string?>(nameof(Body));

    /// <summary>A web address was tapped.</summary>
    public static readonly RoutedEvent<LinkTappedEventArgs> LinkTappedEvent = RoutedEvent.Register<LinkText, LinkTappedEventArgs>(nameof(LinkTapped), RoutingStrategies.Bubble);

    /// <summary>The pictures of custom emoji by name: a <c>:name:</c> in the words that has one is drawn as the picture, a little taller than the words.</summary>
    public static readonly StyledProperty<IReadOnlyDictionary<string, IImage>?> EmojiImagesProperty =
        AvaloniaProperty.Register<LinkText, IReadOnlyDictionary<string, IImage>?>(nameof(EmojiImages));

    public IReadOnlyDictionary<string, IImage>? EmojiImages { get => GetValue(EmojiImagesProperty); set => SetValue(EmojiImagesProperty, value); }

    public string? Body { get => GetValue(BodyProperty); set => SetValue(BodyProperty, value); }

    public event EventHandler<LinkTappedEventArgs>? LinkTapped { add => AddHandler(LinkTappedEvent, value); remove => RemoveHandler(LinkTappedEvent, value); }

    private IReadOnlyList<LinkPreview.Span> _links = Array.Empty<LinkPreview.Span>();

    // It looks and styles like any text block.
    protected override Type StyleKeyOverride => typeof(TextBlock);

    public LinkText() => Tapped += OnTapped;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BodyProperty || change.Property == EmojiImagesProperty || change.Property == FontSizeProperty) Rebuild();
    }

    private readonly HashSet<int> _revealed = new();
    private string? _revealedFor;
    private readonly List<(int Start, int Length, int Id)> _spoilers = new();

    private static readonly IBrush HiddenBrush = new SolidColorBrush(Color.FromRgb(0x6B, 0x6B, 0x6B));
    private static readonly IBrush TintBrush = new SolidColorBrush(Color.FromArgb(0x33, 0x80, 0x80, 0x80));
    private static readonly IBrush QuoteInk = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
    private static readonly FontFamily Mono = new("monospace");

    // A piece of the words with the look the formatting gave it; a spoiler not yet tapped is a bar the words cannot be read through.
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
        var parsed = MessageFormat.Parse(body);
        var images = EmojiImages is { Count: > 0 } found ? found : null;
        _spoilers.Clear();
        if (parsed.Count == 1 && parsed[0].Style == TextStyle.None && images == null && LinkPreview.LinksIn(body).Count == 0)
        {
            _links = Array.Empty<LinkPreview.Span>();
            Inlines?.Clear();
            Text = body;
            return;
        }
        Text = null;
        Inlines ??= new InlineCollection();
        Inlines.Clear();
        var links = new List<LinkPreview.Span>();
        int shown = 0; // where in the text as drawn: a picture of an emoji counts as one character
        foreach (var f in parsed)
        {
            bool hidden = f.Spoiler != 0 && !_revealed.Contains(f.Spoiler);
            int start = shown;
            // A custom emoji that has arrived is its picture; one that has not stays as the :name: it was written.
            void Words(string words)
            {
                if (images == null || hidden) { Inlines.Add(Styled(words, f, hidden)); shown += words.Length; return; }
                foreach (var (piece, name) in CustomEmojiRules.Pieces(words))
                {
                    if (name != null && images.TryGetValue(name, out var picture))
                    {
                        Inlines.Add(new InlineUIContainer(new Image { Source = picture, Height = FontSize * 1.4, Stretch = Stretch.Uniform, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }));
                        shown += 1;
                    }
                    else { Inlines.Add(Styled(piece, f, false)); shown += piece.Length; }
                }
            }
            if (f.IsCode || hidden) { Inlines.Add(Styled(f.Text, f, hidden)); shown += f.Text.Length; }
            else
            {
                int at = 0;
                foreach (var link in LinkPreview.LinksIn(f.Text))
                {
                    if (link.Start > at) Words(f.Text[at..link.Start]);
                    Inlines.Add(Styled(f.Text.Substring(link.Start, link.Length), f, false, underline: true));
                    links.Add(new LinkPreview.Span(shown, link.Length, link.Url));
                    shown += link.Length;
                    at = link.Start + link.Length;
                }
                if (at < f.Text.Length) Words(f.Text[at..]);
            }
            if (f.Spoiler != 0) _spoilers.Add((start, shown - start, f.Spoiler));
        }
        _links = links;
    }

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        if (_links.Count == 0 && _spoilers.Count == 0) return;
        var hit = TextLayout.HitTestPoint(e.GetPosition(this));
        if (!hit.IsInside) return;
        foreach (var link in _links)
            if (hit.TextPosition >= link.Start && hit.TextPosition < link.Start + link.Length)
            {
                e.Handled = true;
                RaiseEvent(new LinkTappedEventArgs(LinkTappedEvent, this, link.Url));
                return;
            }
        foreach (var (start, length, id) in _spoilers)
            if (hit.TextPosition >= start && hit.TextPosition < start + length)
            {
                if (_revealed.Add(id)) { e.Handled = true; Rebuild(); }
                return;
            }
    }
}

/// <summary>Which address was tapped.</summary>
public sealed class LinkTappedEventArgs : RoutedEventArgs
{
    public LinkTappedEventArgs(RoutedEvent routedEvent, object source, string url) : base(routedEvent, source) => Url = url;

    public string Url { get; }
}
