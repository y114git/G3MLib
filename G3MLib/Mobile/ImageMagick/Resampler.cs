namespace ImageMagick;

/// <summary>Resampling of straight-alpha RGBA pixels. Colors are weighted by alpha, so the color of a clear pixel does not bleed into its neighbours.</summary>
internal static class Resampler
{
    // What InterpolativeResize does: each new pixel is placed at the center of its area in the old picture and read there with bilinear interpolation.
    public static byte[] Bilinear(byte[] source, int width, int height, int newWidth, int newHeight)
    {
        var result = new byte[newWidth * newHeight * 4];
        var xScale = (double)width / newWidth;
        var yScale = (double)height / newHeight;
        for (var y = 0; y < newHeight; y++)
        {
            var fy = (y + 0.5) * yScale - 0.5;
            var y0 = (int)Math.Floor(fy);
            var ty = (float)(fy - y0);
            var row0 = Math.Clamp(y0, 0, height - 1);
            var row1 = Math.Clamp(y0 + 1, 0, height - 1);
            for (var x = 0; x < newWidth; x++)
            {
                var fx = (x + 0.5) * xScale - 0.5;
                var x0 = (int)Math.Floor(fx);
                var tx = (float)(fx - x0);
                var col0 = Math.Clamp(x0, 0, width - 1);
                var col1 = Math.Clamp(x0 + 1, 0, width - 1);

                var sum = Premultiplied.Empty
                    .Plus(source, (row0 * width + col0) * 4, (1 - tx) * (1 - ty))
                    .Plus(source, (row0 * width + col1) * 4, tx * (1 - ty))
                    .Plus(source, (row1 * width + col0) * 4, (1 - tx) * ty)
                    .Plus(source, (row1 * width + col1) * 4, tx * ty);
                Store(result, (y * newWidth + x) * 4, sum);
            }
        }

        return result;
    }

    // What Resize does: a separable Mitchell filter, which widens when the picture gets smaller.
    public static byte[] Mitchell(byte[] source, int width, int height, int newWidth, int newHeight)
    {
        var across = Contributions(width, newWidth);
        var down = Contributions(height, newHeight);

        // Premultiplied floats: red, green, blue (already weighted by alpha) and alpha, all 0 to 255.
        var wide = new float[newWidth * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < newWidth; x++)
            {
                var (start, weights) = across[x];
                float r = 0, g = 0, b = 0, a = 0;
                for (var k = 0; k < weights.Length; k++)
                {
                    var at = (y * width + start + k) * 4;
                    var weight = weights[k];
                    var alpha = source[at + 3];
                    r += weight * source[at] * alpha / 255f;
                    g += weight * source[at + 1] * alpha / 255f;
                    b += weight * source[at + 2] * alpha / 255f;
                    a += weight * alpha;
                }

                var to = (y * newWidth + x) * 4;
                wide[to] = r;
                wide[to + 1] = g;
                wide[to + 2] = b;
                wide[to + 3] = a;
            }
        }

        var result = new byte[newWidth * newHeight * 4];
        for (var y = 0; y < newHeight; y++)
        {
            var (start, weights) = down[y];
            for (var x = 0; x < newWidth; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                for (var k = 0; k < weights.Length; k++)
                {
                    var at = ((start + k) * newWidth + x) * 4;
                    var weight = weights[k];
                    r += weight * wide[at];
                    g += weight * wide[at + 1];
                    b += weight * wide[at + 2];
                    a += weight * wide[at + 3];
                }

                var alpha = Math.Clamp(a, 0f, 255f);
                var to = (y * newWidth + x) * 4;
                if (alpha <= 0f)
                    continue;
                var scale = 255f / alpha;
                result[to] = ToByte(r * scale);
                result[to + 1] = ToByte(g * scale);
                result[to + 2] = ToByte(b * scale);
                result[to + 3] = ToByte(alpha);
            }
        }

        return result;
    }

    // Halves a picture for the next mipmap level: the mean of each 2x2 block, weighted by alpha.
    public static byte[] Halve(byte[] source, int width, int height, int newWidth, int newHeight)
    {
        var result = new byte[newWidth * newHeight * 4];
        for (var y = 0; y < newHeight; y++)
        {
            for (var x = 0; x < newWidth; x++)
            {
                var sum = Premultiplied.Empty;
                for (var dy = 0; dy < 2; dy++)
                {
                    for (var dx = 0; dx < 2; dx++)
                    {
                        var sx = Math.Min(width - 1, x * 2 + dx);
                        var sy = Math.Min(height - 1, y * 2 + dy);
                        sum = sum.Plus(source, (sy * width + sx) * 4, 0.25f);
                    }
                }

                Store(result, (y * newWidth + x) * 4, sum);
            }
        }

        return result;
    }

    private static void Store(byte[] result, int at, Premultiplied sum)
    {
        if (sum.A <= 0f)
            return;
        result[at] = ToByte(sum.R / sum.A);
        result[at + 1] = ToByte(sum.G / sum.A);
        result[at + 2] = ToByte(sum.B / sum.A);
        result[at + 3] = ToByte(sum.A);
    }

    // A running total of weighted pixels; the color part is held as color times alpha.
    private readonly record struct Premultiplied(float R, float G, float B, float A)
    {
        public static Premultiplied Empty => default;

        public Premultiplied Plus(byte[] source, int at, float weight)
        {
            var alpha = source[at + 3] * weight;
            return new Premultiplied(
                R + source[at] * alpha,
                G + source[at + 1] * alpha,
                B + source[at + 2] * alpha,
                A + alpha);
        }
    }

    private static byte ToByte(float value) => (byte)Math.Clamp((int)(value + 0.5f), 0, 255);

    private static (int Start, float[] Weights)[] Contributions(int length, int newLength)
    {
        var scale = (double)length / newLength;
        var filterScale = Math.Max(1, scale);
        var support = 2 * filterScale;
        var result = new (int, float[])[newLength];
        for (var i = 0; i < newLength; i++)
        {
            var center = (i + 0.5) * scale;
            var start = Math.Max(0, (int)Math.Floor(center - support + 0.5));
            var end = Math.Min(length, (int)Math.Floor(center + support + 0.5));
            if (end <= start)
            {
                start = Math.Clamp((int)center, 0, length - 1);
                end = start + 1;
            }

            var weights = new float[end - start];
            double sum = 0;
            for (var j = 0; j < weights.Length; j++)
            {
                var weight = MitchellKernel((start + j + 0.5 - center) / filterScale);
                weights[j] = (float)weight;
                sum += weight;
            }

            if (Math.Abs(sum) < 1e-9)
            {
                Array.Clear(weights);
                weights[weights.Length / 2] = 1;
            }
            else
            {
                weights = [.. weights.Select(w => (float)(w / sum))];
            }

            result[i] = (start, weights);
        }

        return result;
    }

    // The Mitchell-Netravali cubic with B = C = 1/3.
    private static double MitchellKernel(double x)
    {
        const double B = 1.0 / 3.0;
        const double C = 1.0 / 3.0;
        x = Math.Abs(x);
        if (x < 1)
            return ((12 - 9 * B - 6 * C) * x * x * x + (-18 + 12 * B + 6 * C) * x * x + (6 - 2 * B)) / 6;
        if (x < 2)
            return ((-B - 6 * C) * x * x * x + (6 * B + 30 * C) * x * x + (-12 * B - 48 * C) * x + (8 * B + 24 * C)) / 6;
        return 0;
    }
}
