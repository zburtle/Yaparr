using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Yaparr.Chat;

namespace Yaparr.Desktop;

/// <summary>
/// A button that shows an emoji and, when clicked, drops down a picker of all the standard emoji: a search box, the quick row, a tab for each group and
/// a grid nine to a row, like the picker of the messages. It is its own control because that one lives in the main window, which cannot be used
/// while a dialog is open over it. Used for the emoji of your status.
/// </summary>
public sealed class StatusEmojiPicker : Button
{
    private const double Cell = 36;
    private const double Size = 21;
    private readonly TextBlock _face;
    private readonly Flyout _flyout;
    private readonly TextBox _search;
    private readonly WrapPanel _grid;
    private readonly TextBlock _title;
    private readonly ScrollViewer _scroll;
    private string _emoji = "";

    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>The emoji chosen, or "" for none.</summary>
    public string Emoji
    {
        get => _emoji;
        set
        {
            _emoji = value ?? "";
            _face.Text = _emoji.Length > 0 ? _emoji : "🙂";
            _face.Opacity = _emoji.Length > 0 ? 1 : 0.35;
            ToolTip.SetTip(this, _emoji.Length > 0 ? "Change the emoji of your status" : "Choose an emoji for your status");
        }
    }

    public StatusEmojiPicker()
    {
        // The colour emoji fonts draw the glyph taller than an ordinary line and high in it: a line half again as tall as the font keeps the whole glyph
        // inside the text (at every display scale), the button does not clip what still spills, and a nudge down puts it in the middle (measured).
        _face = new TextBlock
        {
            FontFamily = MainWindow.EmojiFont, FontSize = 18, LineHeight = 27, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = false,
            RenderTransform = new TranslateTransform(0, 2),
        };
        Content = _face;
        ClipToBounds = false;
        Width = 56;
        HorizontalContentAlignment = HorizontalAlignment.Center;
        VerticalContentAlignment = VerticalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Stretch;
        Padding = new Thickness(0);
        Avalonia.Automation.AutomationProperties.SetName(this, "Status emoji");

        _search = new TextBox { PlaceholderText = "Search emoji", Margin = new Thickness(0, 0, 0, 8) };
        _title = new TextBlock { Classes = { "muted", "small" }, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 6, 0, 4) };
        _grid = new WrapPanel { Width = Cell * 9 };
        _scroll = new ScrollViewer { Content = _grid, Height = Cell * 6, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var quick = new WrapPanel { Width = Cell * 9 };
        foreach (var e in EmojiData.Quick) quick.Children.Add(Pick(e, EmojiData.Find(e)?.Name));
        var tabs = new WrapPanel { Width = Cell * 9, Margin = new Thickness(0, 6, 0, 0) };
        for (int i = 0; i < EmojiData.Groups.Count; i++)
        {
            int index = i;
            var tab = Cell_(MainWindow.GroupIcon(EmojiData.Groups[i].Name), 17);
            ToolTip.SetTip(tab, EmojiData.Groups[i].Name);
            tab.Click += (_, _) => { _search.Text = ""; ShowGroup(index); };
            tabs.Children.Add(tab);
        }
        var none = new Button { Content = "No emoji", Classes = { "ghost" }, Padding = new Thickness(10, 4), FontSize = 13, Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        none.Click += (_, _) => Choose("");

        var panel = new StackPanel { Margin = new Thickness(10) };
        panel.Children.Add(_search);
        panel.Children.Add(quick);
        panel.Children.Add(tabs);
        panel.Children.Add(_title);
        panel.Children.Add(_scroll);
        panel.Children.Add(none);
        _flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft, ShowMode = FlyoutShowMode.Standard };
        Flyout = _flyout;

        _search.TextChanged += (_, _) =>
        {
            var query = _search.Text ?? "";
            if (query.Trim().Length == 0) { ShowGroup(0); return; }
            var found = EmojiData.Search(query, 120);
            _title.Text = found.Count == 0 ? "Nothing found" : found.Count + " emoji";
            Fill(found);
        };
        _flyout.Opened += (_, _) => { _search.Text = ""; ShowGroup(0); _search.Focus(); };
        // Enter in the search takes the first one found.
        _search.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && _grid.Children.Count > 0 && _grid.Children[0] is Control { Tag: string first }) { Choose(first); e.Handled = true; }
        };
        Emoji = "";
    }

    private void ShowGroup(int index)
    {
        var group = EmojiData.Groups[Math.Clamp(index, 0, EmojiData.Groups.Count - 1)];
        _title.Text = group.Name;
        Fill(group.Entries);
    }

    private void Fill(IReadOnlyList<EmojiEntry> entries)
    {
        _grid.Children.Clear();
        foreach (var entry in entries) _grid.Children.Add(Pick(entry.Emoji, entry.Name));
        _scroll.Offset = default;
    }

    private Button Pick(string emoji, string? name)
    {
        var button = Cell_(emoji, Size);
        button.Tag = emoji;
        if (name != null) ToolTip.SetTip(button, name);
        button.Click += (_, _) => Choose(emoji);
        return button;
    }

    private static Button Cell_(string emoji, double size) => new()
    {
        Content = new TextBlock { Text = emoji, FontFamily = MainWindow.EmojiFont, FontSize = size, LineHeight = size * 1.5, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        ClipToBounds = false, Width = Cell, Height = Cell, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
    };

    private void Choose(string emoji)
    {
        Emoji = emoji;
        _flyout.Hide();
        Focus();
    }
}
