using SkiaSharp;
using Yaparr.AppCore;

namespace Yaparr.Tests;

public class PictureTurnTests
{
    // A JPEG of the given size (red on the left half, blue on the right) with an EXIF segment that says how it must be turned.
    private static byte[] Jpeg(int w, int h, int orientation)
    {
        using var bitmap = new SKBitmap(w, h);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Blue);
            canvas.DrawRect(0, 0, w / 2f, h, new SKPaint { Color = SKColors.Red });
        }
        using var encoded = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Jpeg, 95);
        var plain = encoded.ToArray();
        var exif = new byte[]
        {
            0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'M', (byte)'M', 0, 0x2A, 0, 0, 0, 8,
            0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0,
            0, 0, 0, 0,
        };
        return plain.Take(2).Concat(exif).Concat(plain.Skip(2)).ToArray();
    }

    [Theory]
    [InlineData(1, 40, 20)]
    [InlineData(3, 40, 20)]
    [InlineData(6, 20, 40)]
    [InlineData(8, 20, 40)]
    public void A_picture_is_turned_the_way_its_camera_says_before_it_is_sent(int orientation, int width, int height)
    {
        var sent = ImageTools.Prepare(Jpeg(40, 20, orientation), "photo.jpg");

        using var result = SKBitmap.Decode(sent.Bytes);
        Assert.Equal(width, result.Width);
        Assert.Equal(height, result.Height);
    }

    [Fact]
    public void A_picture_turned_a_quarter_keeps_its_left_side_on_top()
    {
        // Orientation 6: the stored picture is turned a quarter clockwise to be upright, so its left half (red) ends up on top.
        using var result = ImageTools.DecodeUpright(Jpeg(40, 20, 6))!;

        Assert.True(result.GetPixel(10, 5).Red > 150 && result.GetPixel(10, 5).Blue < 100);
        Assert.True(result.GetPixel(10, 35).Blue > 150 && result.GetPixel(10, 35).Red < 100);
    }
}
