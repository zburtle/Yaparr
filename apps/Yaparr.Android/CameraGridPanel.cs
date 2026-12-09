using Avalonia;
using Avalonia.Controls;
using Yaparr.AppCore;

namespace Yaparr.AndroidApp;

/// <summary>
/// Lays the cameras of a call out as a grid, as the desktop app does: as many columns as make the pictures biggest in the width of the page without taking much more than a third of its height,
/// the last row centred. Each tile is told its width by the arrangement; <see cref="CameraTileView"/> sizes its picture from that.
/// </summary>
internal sealed class CameraGridPanel : Panel
{
    private const double Gap = 6, NameHeight = 22, Aspect = 16.0 / 9;
    private (int Columns, double Tile) _layout;

    private (int Columns, double Tile) Plan(double width)
    {
        int count = Children.Count(c => c.IsVisible);
        if (count == 0 || double.IsInfinity(width) || width <= 0) return (1, 0);
        double budget = width * 0.8;   // the chat under the call keeps its room
        var best = TileLayout.Best(count, width, budget, Aspect, Gap);
        // The names under the tiles take room of their own: lay out again in what is left.
        best = TileLayout.Best(count, width, Math.Max(budget - best.Rows * NameHeight, 1), Aspect, Gap);
        return (Math.Max(best.Columns, 1), Math.Floor(best.TileWidth));
    }

    protected override Size MeasureOverride(Size available)
    {
        _layout = Plan(available.Width);
        var tile = new Size(_layout.Tile, _layout.Tile / Aspect + NameHeight);
        int shown = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            child.Measure(tile);
            shown++;
        }
        if (shown == 0 || _layout.Tile <= 0) return default;
        int rows = (shown + _layout.Columns - 1) / _layout.Columns;
        return new Size(available.Width, rows * tile.Height + (rows - 1) * Gap);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var plan = Plan(finalSize.Width);
        double tileHeight = plan.Tile / Aspect + NameHeight;
        var shown = Children.Where(c => c.IsVisible).ToList();
        for (int i = 0; i < shown.Count; i++)
        {
            int row = i / plan.Columns, inRow = Math.Min(plan.Columns, shown.Count - row * plan.Columns);
            double rowWidth = inRow * plan.Tile + (inRow - 1) * Gap;
            double x = (finalSize.Width - rowWidth) / 2 + (i % plan.Columns) * (plan.Tile + Gap);
            shown[i].Arrange(new Rect(x, row * (tileHeight + Gap), plan.Tile, tileHeight));
        }
        return finalSize;
    }
}
