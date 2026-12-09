namespace Yaparr.AppCore;

/// <summary>How many columns to lay people's cameras out in, so that the pictures are as big as the room allows (a video call's grid).</summary>
public static class TileLayout
{
    /// <summary>
    /// For <paramref name="count"/> tiles of <paramref name="aspect"/> (width over height) in a space of <paramref name="width"/> by <paramref name="height"/>, with
    /// <paramref name="gap"/> between them: the number of columns that gives the biggest tiles, the rows that takes, and the size of a tile. The last row may have fewer
    /// than the others. With no room, or nothing to lay out, the tiles are 0 by 0.
    /// </summary>
    public static (int Columns, int Rows, double TileWidth, double TileHeight) Best(int count, double width, double height, double aspect = 16.0 / 9, double gap = 6)
    {
        if (count <= 0) return (0, 0, 0, 0);
        if (width <= 0 || height <= 0) return (1, count, 0, 0);
        (int Columns, int Rows, double W, double H) best = (1, count, 0, 0);
        for (int columns = 1; columns <= count; columns++)
        {
            int rows = (count + columns - 1) / columns;
            double byWidth = (width - gap * (columns - 1)) / columns;
            double byHeight = (height - gap * (rows - 1)) / rows * aspect;
            double tile = Math.Min(byWidth, byHeight);
            if (tile > best.W + 0.01) best = (columns, rows, tile, tile / aspect);
        }
        if (best.W < 0) best = (best.Columns, best.Rows, 0, 0);
        return (best.Columns, best.Rows, best.W, best.H);
    }
}
