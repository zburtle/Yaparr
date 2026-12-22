using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Yaparr.Chat;

namespace Yaparr.Plugins.Avalonia;

/// <summary>What was tapped on an <see cref="ActivityBoard"/>: the id of a cell or a button, as the plugin gave it.</summary>
public sealed class CellTappedEventArgs : RoutedEventArgs
{
    public CellTappedEventArgs(RoutedEvent routedEvent, string cell) : base(routedEvent) => Cell = cell;

    public string Cell { get; }
}

/// <summary>
/// Draws what a plugin says (an <see cref="ActivityView"/>): a grid of cells, a line of words and some buttons. It knows nothing of the plugin (the board of a chess game is a grid of
/// 64 cells with a letter on each); it only tells which cell was tapped, and the window passes that on to the plugin.
/// </summary>
public sealed class ActivityBoard : Border
{
    public static readonly StyledProperty<ActivityView?> ViewProperty = AvaloniaProperty.Register<ActivityBoard, ActivityView?>(nameof(View));

    public static readonly RoutedEvent<CellTappedEventArgs> CellTappedEvent = RoutedEvent.Register<ActivityBoard, CellTappedEventArgs>(nameof(CellTapped), RoutingStrategies.Bubble);

    /// <summary>The width and height of one cell (the size of the board follows it): the desktop uses the usual size, a phone a smaller one.</summary>
    public static readonly StyledProperty<double> CellSizeProperty = AvaloniaProperty.Register<ActivityBoard, double>(nameof(CellSize), 38);

    /// <summary>The widest the board may be, so that a board with many columns (Scrabble has 15) fits a narrow screen; 0 for no limit. Cells shrink to fit.</summary>
    public static readonly StyledProperty<double> MaxBoardWidthProperty = AvaloniaProperty.Register<ActivityBoard, double>(nameof(MaxBoardWidth), 0);

    // The colours of a board. They do not follow the theme: a board looks the same to both players.
    private static readonly IBrush Light = new SolidColorBrush(Color.Parse("#F0D9B5"));
    private static readonly IBrush Dark = new SolidColorBrush(Color.Parse("#B58863"));
    private static readonly IBrush Hint = new SolidColorBrush(Color.Parse("#9BC27A"));
    private static readonly IBrush Last = new SolidColorBrush(Color.Parse("#E8D86A"));
    private static readonly IBrush Chosen = new SolidColorBrush(Color.Parse("#3B82F6"));
    private static readonly IBrush TripleWord = new SolidColorBrush(Color.Parse("#D9534F"));
    private static readonly IBrush DoubleWord = new SolidColorBrush(Color.Parse("#F2A7B3"));
    private static readonly IBrush TripleLetter = new SolidColorBrush(Color.Parse("#3F7FBF"));
    private static readonly IBrush DoubleLetter = new SolidColorBrush(Color.Parse("#A9D0EE"));
    private static readonly IBrush Empty = new SolidColorBrush(Color.Parse("#C9DBC3"));
    private static readonly IBrush TileFace = new SolidColorBrush(Color.Parse("#F3E3B0"));
    private static readonly IBrush RackFace = new SolidColorBrush(Color.Parse("#E4C98A"));
    private static readonly IBrush Pending = new SolidColorBrush(Color.Parse("#FFD27A"));
    private static readonly IBrush InkWhite = new SolidColorBrush(Color.Parse("#FFFFFF"));
    private static readonly IBrush InkBlack = new SolidColorBrush(Color.Parse("#111111"));

    public ActivityBoard()
    {
        Focusable = false;
    }

    public ActivityView? View { get => GetValue(ViewProperty); set => SetValue(ViewProperty, value); }

    public double CellSize { get => GetValue(CellSizeProperty); set => SetValue(CellSizeProperty, value); }

    public double MaxBoardWidth { get => GetValue(MaxBoardWidthProperty); set => SetValue(MaxBoardWidthProperty, value); }

    /// <summary>Raised (and passed up) when a cell or a button is tapped.</summary>
    public event EventHandler<CellTappedEventArgs>? CellTapped
    {
        add => AddHandler(CellTappedEvent, value!);
        remove => RemoveHandler(CellTappedEvent, value!);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewProperty) Rebuild(change.GetNewValue<ActivityView?>());
        else if (change.Property == MaxBoardWidthProperty) Rebuild(View);
        else if (change.Property == CellSizeProperty) Rebuild(View);
    }

    private StrokeCanvas? _page;

    private void Rebuild(ActivityView? view)
    {
        if (view == null) { Child = null; _page = null; return; }
        // A page being drawn on or dragged stays: building a new one would end the drag, so it is given the new page in place.
        if (_page is { IsBusy: true, Parent: not null } busy && view.Canvas is { } fresh && _placing == null && busy.TryUpdate(fresh)) return;
        _page = null;
        var size = MaxBoardWidth > 0 ? Math.Min(CellSize, Math.Floor(MaxBoardWidth / view.Columns)) : CellSize;
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        for (int c = 0; c < view.Columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(size, GridUnitType.Pixel));
        int rows = (view.Cells.Count + view.Columns - 1) / view.Columns;
        for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition(size, GridUnitType.Pixel));
        for (int i = 0; i < view.Cells.Count; i++)
        {
            var cell = view.Cells[i];
            var tile = new Border
            {
                Background = cell.Shade switch
                {
                    "dark" => Dark, "hint" => Hint, "last" => Last, "tw" => TripleWord, "dw" => DoubleWord, "tl" => TripleLetter, "dl" => DoubleLetter,
                    "empty" => Empty, "tile" => TileFace, "rack" => RackFace, "pending" => Pending, "none" => Brushes.Transparent, _ => Light,
                },
                BorderBrush = Chosen, BorderThickness = new Thickness(cell.Selected ? 3 : 0),
                Cursor = cell.Tappable ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
                Child = new TextBlock
                {
                    Text = cell.Text, FontSize = size * 0.68, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = cell.Ink == "white" ? InkWhite : InkBlack,
                    FontFamily = new FontFamily("Segoe UI Symbol, Noto Sans Symbols 2, Apple Symbols, DejaVu Sans, sans-serif"),
                },
            };
            Grid.SetColumn(tile, i % view.Columns);
            Grid.SetRow(tile, i / view.Columns);
            if (cell.Tappable)
            {
                var id = cell.Id;
                tile.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left) { e.Handled = true; Raise(id); } };
            }
            grid.Children.Add(tile);
        }
        var width = view.Canvas != null ? (MaxBoardWidth > 0 ? MaxBoardWidth : CellSize * 12) : size * view.Columns;
        var stack = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
        if (view.Cells.Count > 0) stack.Children.Add(grid);
        if (view.Canvas is { } canvas)
        {
            var page = new StrokeCanvas(canvas, width, _placing?.Hint);
            _page = page;
            page.StrokeDrawn += text => Raise("stroke:" + text);
            page.Moved += (reference, x, y) => Raise($"move:{reference}:{x}:{y}");
            page.Placed += (x, y) =>
            {
                if (_placing is not { } placing) return;
                _placing = null;
                Rebuild(View);
                Raise(placing.CellFor(x, y));
            };
            stack.Children.Add(page);
        }
        if (view.Status.Length > 0) stack.Children.Add(new TextBlock { Text = view.Status, TextWrapping = TextWrapping.Wrap, MaxWidth = width, FontWeight = FontWeight.SemiBold });
        if (view.Footer.Length > 0)
            stack.Children.Add(new TextBlock { Text = view.Footer, TextWrapping = TextWrapping.Wrap, MaxWidth = width, FontSize = 12, Opacity = 0.75 });
        if (view.Buttons.Count > 0)
        {
            // Colour swatches in a row of their own, above the other buttons.
            var swatches = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = width };
            var row = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = width };
            var groups = new Dictionary<string, Grid>();
            foreach (var button in view.Buttons)
            {
                var id = button.Id;
                var grouped = button.Group.Length > 0;
                var b = button.Color.Length > 0 ? Swatch(button, grouped) : button.Icon.Length > 0 ? IconTool(button, grouped) : Tool(button);
                b.Click += (_, e) => { e.Handled = true; if (_placing != null) { _placing = null; Rebuild(View); } Raise(id); };
                if (grouped)
                {
                    // A row of its own, every button the same share of the width.
                    if (!groups.TryGetValue(button.Group, out var rowGrid))
                    {
                        groups[button.Group] = rowGrid = new Grid { Width = width, Margin = new Thickness(0, 0, 0, 6) };
                        stack.Children.Add(rowGrid);
                    }
                    rowGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                    Grid.SetColumn(b, rowGrid.ColumnDefinitions.Count - 1);
                    b.HorizontalAlignment = HorizontalAlignment.Center;
                    rowGrid.Children.Add(b);
                }
                else (button.Color.Length > 0 ? swatches : row).Children.Add(b);
            }
            if (swatches.Children.Count > 0) stack.Children.Add(swatches);
            if (row.Children.Count > 0) stack.Children.Add(row);
        }
        Child = stack;
    }

    // The chosen one is drawn with a ring in the text colour of the message, and a little bolder.
    private static Button Tool(ActivityButton button)
    {
        var b = new Button
        {
            Content = button.Text, Padding = new Thickness(14, 6), Margin = new Thickness(0, 0, 8, 8), CornerRadius = new CornerRadius(18),
            FontWeight = button.Active ? FontWeight.Bold : FontWeight.Normal, BorderThickness = new Thickness(button.Active ? 2 : 0)
        };
        if (button.Active) b.Bind(Button.BorderBrushProperty, b.GetObservable(global::Avalonia.Controls.Documents.TextElement.ForegroundProperty));
        return b;
    }

    // Paths on a 24 by 24 square (the Material icons these are drawn from), kept here so no package is needed.
    private static readonly Dictionary<string, string> Icons = new()
    {
        ["eraser"] = "M16.24 3.56l4.95 4.95c.78.79.78 2.05 0 2.84L12 20.53a4 4 0 0 1-5.66 0L2.81 17c-.78-.79-.78-2.05 0-2.84l10.6-10.6c.79-.78 2.05-.78 2.83 0M4.22 15.58l3.54 3.53c.78.79 2.04.79 2.83 0l3.53-3.53-4.95-4.95-4.95 4.95z",
        ["text"] = "M5 4v3h5.5v12h3V7H19V4z",
        ["image"] = "M21 19V5c0-1.1-.9-2-2-2H5c-1.1 0-2 .9-2 2v14c0 1.1.9 2 2 2h14c1.1 0 2-.9 2-2zM8.5 13.5l2.5 3.01L14.5 12l4.5 6H5l3.5-4.5z",
        ["undo"] = "M12.5 8c-2.65 0-5.05.99-6.9 2.6L2 7v9h9l-3.62-3.62c1.39-1.16 3.16-1.88 5.12-1.88 3.54 0 6.55 2.31 7.6 5.5l2.37-.78C21.08 11.03 17.15 8 12.5 8z",
        ["move"] = "M10 9h4V6h3l-5-5-5 5h3v3zm-1 1H6V7l-5 5 5 5v-3h3v-4zm14 2l-5-5v3h-3v4h3v3l5-5zm-9 3h-4v3H7l5 5 5-5h-3v-3z",
        ["trash"] = "M6 19c0 1.1.9 2 2 2h8c1.1 0 2-.9 2-2V7H6v12zM19 4h-3.5l-1-1h-5l-1 1H5v2h14V4z",
    };

    // A button that is a picture: a rounded square the same size as a swatch's, with the picture in the text colour. The pens are lines as thick as the pen is.
    private static Button IconTool(ActivityButton button, bool grouped)
    {
        Control picture;
        if (button.Icon.StartsWith("pen", StringComparison.Ordinal) && button.Icon.Length == 4 && char.IsAsciiDigit(button.Icon[3]))
        {
            var thickness = new[] { 2.0, 4, 8, 14 }[Math.Clamp(button.Icon[3] - '1', 0, 3)];
            picture = new Border { Width = 26, Height = thickness, CornerRadius = new CornerRadius(thickness / 2), VerticalAlignment = VerticalAlignment.Center };
            picture.Bind(Border.BackgroundProperty, picture.GetObservable(global::Avalonia.Controls.Documents.TextElement.ForegroundProperty));
        }
        else if (Icons.TryGetValue(button.Icon, out var path))
            picture = new PathIcon { Data = Geometry.Parse(path), Width = 22, Height = 22 };
        else return Tool(button);
        var b = new Button
        {
            Content = new Grid { Width = 32, Height = 32, Children = { picture } }, Padding = new Thickness(6), Margin = grouped ? new Thickness(0) : new Thickness(0, 0, 8, 8),
            CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(2), BorderBrush = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        if (picture is Border) ((Grid)b.Content).HorizontalAlignment = HorizontalAlignment.Center;
        if (button.Active) b.Bind(Button.BorderBrushProperty, b.GetObservable(global::Avalonia.Controls.Documents.TextElement.ForegroundProperty));
        ToolTip.SetTip(b, button.Text);
        global::Avalonia.Automation.AutomationProperties.SetName(b, button.Text);
        return b;
    }

    private static Button Swatch(ActivityButton button, bool grouped)
    {
        var colour = Color.Parse(button.Color);
        var dot = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(colour), BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x80, 0x80, 0x80)), BorderThickness = new Thickness(1) };
        var ring = new Border { Padding = new Thickness(3), CornerRadius = new CornerRadius(20), BorderThickness = new Thickness(3), BorderBrush = Brushes.Transparent, Child = dot };
        var b = new Button { Content = ring, Padding = new Thickness(2), Margin = grouped ? new Thickness(0) : new Thickness(0, 0, 6, 8), Background = Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(22) };
        if (button.Active) ring.Bind(Border.BorderBrushProperty, b.GetObservable(global::Avalonia.Controls.Documents.TextElement.ForegroundProperty));
        ToolTip.SetTip(b, button.Text);
        global::Avalonia.Automation.AutomationProperties.SetName(b, button.Text);
        return b;
    }

    private (string Hint, Func<int, int, string> CellFor)? _placing;

    /// <summary>
    /// The next tap on the page puts something on it: <paramref name="hint"/> tells the person ("Tap where the words go"), and <paramref name="cellFor"/> makes the cell the plugin is told
    /// about from where they tapped (in the page's units). Any button pressed first cancels it.
    /// </summary>
    public void StartPlacing(string hint, Func<int, int, string> cellFor)
    {
        _placing = (hint, cellFor);
        Rebuild(View);
    }

    /// <summary>Words to put on the page: the next tap says where. Tells the plugin <c>text:x:y:words</c>.</summary>
    public void PlaceText(string words) => StartPlacing("Tap where the words go.", (x, y) => $"text:{x}:{y}:{words}");

    /// <summary>
    /// A picture (already stored by the app) to put on the page, 40% of the page wide: the next tap says where its middle goes. Tells the plugin
    /// <c>image:x:y:width:bytes:hash</c>.
    /// </summary>
    public void PlacePicture(Attachment picture)
    {
        if (View?.Canvas is not { } page || picture.Width < 1 || picture.Height < 1) return;
        var w = (int)Math.Round(page.Width * 0.4);
        var h = (int)Math.Round((double)w * picture.Height / picture.Width);
        StartPlacing("Tap where the picture goes.", (x, y) =>
            $"image:{Math.Clamp(x - w / 2, 0, Math.Max(0, page.Width - w))}:{Math.Clamp(y - h / 2, 0, Math.Max(0, page.Height - h))}:{w}:{picture.Size}:{picture.Hash}");
    }

    private void Raise(string cell) => RaiseEvent(new CellTappedEventArgs(CellTappedEvent, cell));
}
