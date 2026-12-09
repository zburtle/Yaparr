namespace Yaparr.Screen;

/// <summary>
/// Blurs what is behind the person in a camera picture (NV12, as the capture hands it to the encoder), in place: the picture is shrunk to a small copy
/// that <see cref="PersonMask"/> looks at, and to a smaller one (an eighth across) that is blurred; then each pixel is the sharp picture where the person
/// is and the blurred one, stretched back, where they are not, with the mask's soft edge in between. All of it on the processor, a few milliseconds for
/// a 1280x720 picture; used from the capture's thread only.
/// </summary>
public sealed unsafe class BackgroundBlur : IDisposable
{
    private const int Shrink = 8;   // the blurred copy is this many times smaller across (a box blur on it is a wide, soft blur on the picture)
    private const int Radius = 2, Passes = 3;
    private readonly PersonMask _model = new();
    private int _width, _height, _smallW, _smallH;
    private int[] _ySmall = [], _uvSmall = [], _tmp = [];
    private int[] _x0 = [], _xw = [], _cx0 = [], _cxw = [], _mx0 = [], _mxw = [];
    private int[] _yRow = [], _uvRow = [], _mRow = [];

    /// <summary>Blurs the background of an NV12 picture in place, held in two arrays (the brightness, then the colour).</summary>
    public void Apply(Span<byte> y, int yStride, Span<byte> uv, int uvStride, int width, int height)
    {
        if ((long)yStride * height > y.Length || (long)uvStride * (height / 2) > uv.Length) throw new ArgumentException("The picture is bigger than its arrays.");
        fixed (byte* py = y, puv = uv) Apply(py, yStride, puv, uvStride, width, height);
    }

    /// <summary>Blurs the background of an NV12 picture in place.</summary>
    public void Apply(byte* y, int yStride, byte* uv, int uvStride, int width, int height)
    {
        if (width < Shrink * 2 || height < Shrink * 2) return;
        if (width != _width || height != _height) Prepare(width, height);
        FillModelInput(y, yStride, uv, uvStride);
        var mask = _model.Run();
        ShrinkAndBlur(y, yStride, uv, uvStride);
        fixed (byte* m = mask) Blend(y, yStride, uv, uvStride, m);
    }

    private void Prepare(int width, int height)
    {
        (_width, _height) = (width, height);
        _smallW = (width + Shrink - 1) / Shrink;
        _smallH = (height + Shrink - 1) / Shrink;
        _ySmall = new int[_smallW * _smallH];
        _uvSmall = new int[_smallW * _smallH * 2];
        _tmp = new int[_smallW * _smallH * 2];
        // For each column: which two columns of the small picture (and of the mask) it lies between, and how far along (0 to 256).
        (_x0, _xw) = Steps(width, _smallW);
        (_cx0, _cxw) = Steps(width / 2, _smallW);
        (_mx0, _mxw) = Steps(width, PersonMask.Width);
        _yRow = new int[_smallW];
        _uvRow = new int[_smallW * 2];
        _mRow = new int[PersonMask.Width];
    }

    private static (int[] Index, int[] Weight) Steps(int size, int small)
    {
        var index = new int[size];
        var weight = new int[size];
        for (int x = 0; x < size; x++)
        {
            float at = (x + 0.5f) * small / size - 0.5f;
            if (at < 0) at = 0;
            int i = Math.Min((int)at, small - 2 < 0 ? 0 : small - 2);
            index[x] = i;
            weight[x] = Math.Clamp((int)((at - i) * 256), 0, 256);
        }
        return (index, weight);
    }

    // The model's input: the picture at 256x144 (the nearest pixel of each), as red, green and blue (BT.601).
    private void FillModelInput(byte* y, int yStride, byte* uv, int uvStride)
    {
        var input = _model.Input;
        const int plane = PersonMask.Width * PersonMask.Height;
        for (int my = 0; my < PersonMask.Height; my++)
        {
            int py = Math.Min((int)((my + 0.5f) * _height / PersonMask.Height), _height - 1);
            byte* yRow = y + (long)py * yStride;
            byte* uvRow = uv + (long)(py / 2) * uvStride;
            for (int mx = 0; mx < PersonMask.Width; mx++)
            {
                int px = Math.Min((int)((mx + 0.5f) * _width / PersonMask.Width), _width - 1);
                float c = 1.164f * (yRow[px] - 16), d = uvRow[px & ~1] - 128, e = uvRow[(px & ~1) + 1] - 128;
                int at = my * PersonMask.Width + mx;
                input[at] = Unit(c + 1.596f * e);
                input[plane + at] = Unit(c - 0.392f * d - 0.813f * e);
                input[2 * plane + at] = Unit(c + 2.017f * d);
            }
        }
    }

    private static float Unit(float v) => v <= 0 ? 0 : v >= 255 ? 1 : v / 255f;

    // The small copies (each pixel the average of a block), blurred with a few box blurs.
    private void ShrinkAndBlur(byte* y, int yStride, byte* uv, int uvStride)
    {
        Array.Clear(_ySmall);
        Array.Clear(_uvSmall);
        for (int py = 0; py < _height; py++)
        {
            byte* row = y + (long)py * yStride;
            int sy = py / Shrink * _smallW;
            for (int bx = 0, x = 0; bx < _smallW; bx++)
            {
                int end = Math.Min(x + Shrink, _width), sum = 0;
                for (; x < end; x++) sum += row[x];
                _ySmall[sy + bx] += sum;
            }
        }
        int half = Shrink / 2, cw = _width / 2, ch = _height / 2;
        for (int py = 0; py < ch; py++)
        {
            byte* row = uv + (long)py * uvStride;
            int sy = Math.Min(py / half, _smallH - 1) * _smallW;
            for (int bx = 0, x = 0; bx < _smallW; bx++)
            {
                int end = bx == _smallW - 1 ? cw : Math.Min(x + half, cw), su = 0, sv = 0;
                for (; x < end; x++) { su += row[x * 2]; sv += row[x * 2 + 1]; }
                _uvSmall[(sy + bx) * 2] += su;
                _uvSmall[(sy + bx) * 2 + 1] += sv;
            }
        }
        // Each sum over its block: the last row and column of blocks may be cut short by the edge of the picture.
        for (int sy = 0; sy < _smallH; sy++)
        {
            int rows = Math.Min(Shrink, _height - sy * Shrink);
            int crows = sy == _smallH - 1 ? ch - sy * half : Math.Min(half, ch - sy * half);
            for (int sx = 0; sx < _smallW; sx++)
            {
                int i = sy * _smallW + sx;
                int cols = Math.Min(Shrink, _width - sx * Shrink);
                int ccols = sx == _smallW - 1 ? cw - sx * half : Math.Min(half, cw - sx * half);
                _ySmall[i] /= Math.Max(rows * cols, 1);
                int n = crows * ccols;
                _uvSmall[i * 2] = n <= 0 ? 128 : _uvSmall[i * 2] / n;
                _uvSmall[i * 2 + 1] = n <= 0 ? 128 : _uvSmall[i * 2 + 1] / n;
            }
        }
        for (int pass = 0; pass < Passes; pass++) { BoxBlur(_ySmall, 1); BoxBlur(_uvSmall, 2); }
    }

    // One box blur across and one down, of a small picture with this many values a pixel; the edges repeat the last pixel.
    private void BoxBlur(int[] picture, int channels)
    {
        int w = _smallW, h = _smallH, span = 2 * Radius + 1;
        var line = _tmp;
        for (int row = 0; row < h; row++)
            for (int ch = 0; ch < channels; ch++)
            {
                int sum = 0;
                for (int k = -Radius; k <= Radius; k++) sum += picture[(row * w + Math.Clamp(k, 0, w - 1)) * channels + ch];
                for (int x = 0; x < w; x++)
                {
                    line[x] = sum / span;
                    sum += picture[(row * w + Math.Min(x + Radius + 1, w - 1)) * channels + ch] - picture[(row * w + Math.Max(x - Radius, 0)) * channels + ch];
                }
                for (int x = 0; x < w; x++) picture[(row * w + x) * channels + ch] = line[x];
            }
        for (int x = 0; x < w; x++)
            for (int ch = 0; ch < channels; ch++)
            {
                int sum = 0;
                for (int k = -Radius; k <= Radius; k++) sum += picture[(Math.Clamp(k, 0, h - 1) * w + x) * channels + ch];
                for (int row = 0; row < h; row++)
                {
                    line[row] = sum / span;
                    sum += picture[(Math.Min(row + Radius + 1, h - 1) * w + x) * channels + ch] - picture[(Math.Max(row - Radius, 0) * w + x) * channels + ch];
                }
                for (int row = 0; row < h; row++) picture[(row * w + x) * channels + ch] = line[row];
            }
    }

    // Each pixel: the sharp picture where the person is, the blurred copy (stretched back smoothly) where they are not.
    private void Blend(byte* y, int yStride, byte* uv, int uvStride, byte* mask)
    {
        int mH = PersonMask.Height, mW = PersonMask.Width;
        for (int py = 0; py < _height; py++)
        {
            // This row of the mask and of the blurred copy, from the two rows around it.
            var (sy, syw) = Between(py, _height, _smallH);
            var (my, myw) = Between(py, _height, mH);
            for (int x = 0; x < _smallW; x++) _yRow[x] = Lerp(_ySmall[sy * _smallW + x], _ySmall[(sy + 1) * _smallW + x], syw);
            for (int x = 0; x < mW; x++) _mRow[x] = Lerp(mask[my * mW + x], mask[(my + 1) * mW + x], myw);
            byte* row = y + (long)py * yStride;
            for (int px = 0; px < _width; px++)
            {
                int m = Lerp(_mRow[_mx0[px]], _mRow[_mx0[px] + 1], _mxw[px]);
                if (m >= 255) continue;
                int b = Lerp(_yRow[_x0[px]], _yRow[_x0[px] + 1], _xw[px]);
                row[px] = (byte)(b + ((row[px] - b) * m + 127) / 255);
            }
            if ((py & 1) != 0 || py / 2 >= _height / 2) continue;
            // The colour of this pair of rows, at half the size.
            int cy = py / 2;
            var (csy, csyw) = Between(cy, _height / 2, _smallH);
            for (int x = 0; x < _smallW * 2; x++) _uvRow[x] = Lerp(_uvSmall[csy * _smallW * 2 + x], _uvSmall[(csy + 1) * _smallW * 2 + x], csyw);
            byte* crow = uv + (long)cy * uvStride;
            for (int px = 0; px < _width / 2; px++)
            {
                int m = Lerp(_mRow[_mx0[px * 2]], _mRow[_mx0[px * 2] + 1], _mxw[px * 2]);
                if (m >= 255) continue;
                int i = _cx0[px], w = _cxw[px];
                int bu = Lerp(_uvRow[i * 2], _uvRow[(i + 1) * 2], w), bv = Lerp(_uvRow[i * 2 + 1], _uvRow[(i + 1) * 2 + 1], w);
                crow[px * 2] = (byte)(bu + ((crow[px * 2] - bu) * m + 127) / 255);
                crow[px * 2 + 1] = (byte)(bv + ((crow[px * 2 + 1] - bv) * m + 127) / 255);
            }
        }
    }

    private static (int Index, int Weight) Between(int at, int size, int small)
    {
        float f = (at + 0.5f) * small / size - 0.5f;
        if (f < 0) f = 0;
        int i = Math.Min((int)f, Math.Max(small - 2, 0));
        return (i, Math.Clamp((int)((f - i) * 256), 0, 256));
    }

    private static int Lerp(int a, int b, int weight) => a + (((b - a) * weight) >> 8);

    public void Dispose() => _model.Dispose();
}
