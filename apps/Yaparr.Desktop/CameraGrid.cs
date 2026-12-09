using Avalonia;
using Avalonia.Controls;
using Yaparr.AppCore;

namespace Yaparr.Desktop;

/// <summary>
/// The cameras of a call as a grid that fills the room it is given: each picture as big as that allows, in rows of the same number of columns (the last row,
/// when it is shorter, in the middle). It lives where a shared screen is watched (in the main window over the chat, or in a window of its own) and has the tiles
/// of <see cref="CameraTile"/> in it; taking them out (<see cref="DisposeTiles"/>) stops their decoders.
/// </summary>
public sealed class CameraGrid : Panel
{
    private const double Gap = 6, Aspect = 16.0 / 9;

    /// <summary>Raised when a tile is added or taken out.</summary>
    public event Action? TilesChanged;

    public int Count => Children.Count;

    public IEnumerable<CameraTile> Tiles => Children.OfType<CameraTile>();

    /// <summary>Adds a tile, as the first when <paramref name="first"/> (your own).</summary>
    public void Add(CameraTile tile, bool first)
    {
        if (first) Children.Insert(0, tile); else Children.Add(tile);
        TilesChanged?.Invoke();
    }

    /// <summary>Takes a tile out and stops it.</summary>
    public bool Remove(CameraTile tile)
    {
        if (!Children.Remove(tile)) return false;
        tile.Stop();
        TilesChanged?.Invoke();
        return true;
    }

    /// <summary>Stops every tile's decoder and takes them all out.</summary>
    public void DisposeTiles()
    {
        foreach (var tile in Tiles.ToList()) tile.Stop();
        Children.Clear();
    }

    protected override Size MeasureOverride(Size available)
    {
        var size = new Size(double.IsInfinity(available.Width) ? 640 : available.Width, double.IsInfinity(available.Height) ? 360 : available.Height);
        var (_, _, w, h) = TileLayout.Best(Children.Count, size.Width, size.Height, Aspect, Gap);
        foreach (var child in Children) child.Measure(new Size(Math.Max(w, 0), Math.Max(h, 0)));
        return size;
    }

    protected override Size ArrangeOverride(Size final)
    {
        int count = Children.Count;
        var (columns, rows, w, h) = TileLayout.Best(count, final.Width, final.Height, Aspect, Gap);
        if (count == 0 || w <= 0) { foreach (var child in Children) child.Arrange(default); return final; }
        double top = (final.Height - (rows * h + Gap * (rows - 1))) / 2;
        for (int i = 0; i < count; i++)
        {
            int row = i / columns;
            int inRow = row == rows - 1 ? count - row * columns : columns;
            double left = (final.Width - (inRow * w + Gap * (inRow - 1))) / 2 + (i % columns) * (w + Gap);
            Children[i].Arrange(new Rect(left, top + row * (h + Gap), w, h));
        }
        return final;
    }
}
