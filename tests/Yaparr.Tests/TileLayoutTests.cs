using Yaparr.AppCore;
using Xunit;

namespace Yaparr.Tests;

public class TileLayoutTests
{
    [Fact]
    public void One_tile_fills_the_room_it_fits()
    {
        var (c, r, w, h) = TileLayout.Best(1, 1600, 900, 16.0 / 9, 0);
        Assert.Equal((1, 1), (c, r));
        Assert.Equal(1600, w, 1);
        Assert.Equal(900, h, 1);
    }

    [Fact]
    public void Four_tiles_in_a_wide_room_make_two_by_two()
    {
        var (c, r, _, _) = TileLayout.Best(4, 1600, 900, 16.0 / 9, 0);
        Assert.Equal((2, 2), (c, r));
    }

    [Fact]
    public void A_tall_narrow_room_stacks_the_tiles()
    {
        var (c, r, _, _) = TileLayout.Best(3, 300, 900, 16.0 / 9, 0);
        Assert.Equal((1, 3), (c, r));
    }

    [Fact]
    public void Tiles_never_overflow_the_room()
    {
        for (int n = 1; n <= 16; n++)
            foreach (var (rw, rh) in new[] { (1600.0, 900.0), (500.0, 700.0), (900.0, 200.0) })
            {
                var (c, r, w, h) = TileLayout.Best(n, rw, rh, 16.0 / 9, 6);
                Assert.True(c * w + 6 * (c - 1) <= rw + 0.01);
                Assert.True(r * h + 6 * (r - 1) <= rh + 0.01);
            }
    }

    [Fact]
    public void Nothing_to_show_or_no_room_gives_nothing()
    {
        Assert.Equal((0, 0, 0.0, 0.0), TileLayout.Best(0, 800, 600));
        Assert.Equal(0, TileLayout.Best(3, 0, 0).TileWidth);
    }
}
