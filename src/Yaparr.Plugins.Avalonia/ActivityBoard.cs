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

    private void Rebuild(ActivityView? view)
    {
        if (view == null) { Child = null; return; }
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
            var page = new StrokeCanvas(canvas, width);
            page.StrokeDrawn += text => Raise("stroke:" + text);
            stack.Children.Add(page);
        }
        stack.Children.Add(new TextBlock { Text = view.Status, TextWrapping = TextWrapping.Wrap, MaxWidth = width, FontWeight = FontWeight.SemiBold });
        if (view.Footer.Length > 0)
            stack.Children.Add(new TextBlock { Text = view.Footer, TextWrapping = TextWrapping.Wrap, MaxWidth = width, FontSize = 12, Opacity = 0.75 });
        if (view.Buttons.Count > 0)
        {
            var row = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = width };
            foreach (var button in view.Buttons)
            {
                var id = button.Id;
                var b = new Button { Content = button.Text, Padding = new Thickness(10, 3), Margin = new Thickness(0, 0, 6, 6) };
                b.Click += (_, e) => { e.Handled = true; Raise(id); };
                row.Children.Add(b);
            }
            stack.Children.Add(row);
        }
        Child = stack;
    }

    private void Raise(string cell) => RaiseEvent(new CellTappedEventArgs(CellTappedEvent, cell));
}
