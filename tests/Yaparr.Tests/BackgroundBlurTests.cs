using System.Diagnostics;
using Yaparr.Screen;

namespace Yaparr.Tests;

/// <summary>Background blur for the camera of a video call: the person model, and the blur of an NV12 picture.</summary>
public class BackgroundBlurTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void The_person_model_is_built_in_and_runs()
    {
        Assert.Null(PersonMask.WhyNotSupported);
        using var model = new PersonMask();
        model.Input.Fill(0.5f);
        var mask = model.Run();
        Assert.Equal(PersonMask.Width * PersonMask.Height, mask.Length);
    }

    [Fact]
    public void ONNX_Runtime_is_told_to_report_nothing_before_it_starts()
    {
        _ = PersonMask.WhyNotSupported;
        Assert.Equal("1", Environment.GetEnvironmentVariable("ORT_DISABLE_TELEMETRY"));
    }

    [Fact]
    public void A_busy_background_comes_out_smooth_and_the_picture_keeps_its_size_and_colour()
    {
        const int w = 1280, h = 720;
        // A checkerboard of 4-pixel squares: nothing the model takes for a person, so all of it is background.
        var y = new byte[w * h];
        var uv = new byte[w * h / 2];
        for (int py = 0; py < h; py++)
            for (int px = 0; px < w; px++) y[py * w + px] = (byte)(((px / 4 + py / 4) & 1) == 0 ? 40 : 200);
        Array.Fill(uv, (byte)128);
        double before = Busyness(y, w, h);
        using var blur = new BackgroundBlur();
        {
            blur.Apply(y, w, uv, w, w, h);   // the first picture: the model is warmed up
            var clock = Stopwatch.StartNew();
            const int runs = 10;
            for (int i = 0; i < runs; i++) blur.Apply(y, w, uv, w, w, h);
            output.WriteLine($"{clock.Elapsed.TotalMilliseconds / runs:F1} ms a 1280x720 picture");
        }
        double after = Busyness(y, w, h);
        output.WriteLine($"busyness {before:F1} -> {after:F1}");
        Assert.True(after < before / 10, $"the background is still busy: {before:F1} -> {after:F1}");
        double mean = y.Average(v => (double)v);
        Assert.InRange(mean, 110, 130);   // the grey in between, not darker or lighter
        Assert.All(uv, v => Assert.InRange(v, (byte)126, (byte)130));
    }

    [Fact]
    public void A_picture_too_small_to_shrink_is_left_as_it_is()
    {
        var y = new byte[8 * 8];
        var uv = new byte[8 * 4];
        Random.Shared.NextBytes(y);
        var copy = y.ToArray();
        using var blur = new BackgroundBlur();
        blur.Apply(y, 8, uv, 8, 8, 8);
        Assert.Equal(copy, y);
    }

    // How much neighbouring pixels differ, on average.
    private static double Busyness(byte[] y, int w, int h)
    {
        long sum = 0;
        for (int py = 0; py < h; py++)
            for (int px = 1; px < w; px++) sum += Math.Abs(y[py * w + px] - y[py * w + px - 1]);
        return (double)sum / (h * (w - 1));
    }
}
