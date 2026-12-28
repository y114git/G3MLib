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

    public static byte[] Nearest(byte[] source, int width, int height, int newWidth, int newHeight)
    {
        var result = new byte[newWidth * newHeight * 4];
        for (var y = 0; y < newHeight; y++)
        {
            var row = Math.Min((int)((y + 0.5) * height / newHeight), height - 1) * width;
            for (var x = 0; x < newWidth; x++)
            {
                var column = Math.Min((int)((x + 0.5) * width / newWidth), width - 1);
                source.AsSpan((row + column) * 4, 4).CopyTo(result.AsSpan((y * newWidth + x) * 4));
            }
        }

        return result;
    }

    // What Resize does to a picture with alpha, step for step: a Mitchell filter, the axis with the larger factor first, each pass rounded to bytes.
    // shortcut: Magick.NET shrinks a file without alpha or palette with Lanczos (a few steps of difference); pass that on from the decoder if it ever matters.
    public static byte[] Resize(byte[] source, int width, int height, int newWidth, int newHeight)
    {
        var across = Contributions(width, newWidth);
        var down = Contributions(height, newHeight);
        if ((double)newWidth / width > (double)newHeight / height)
        {
            var wide = Filter(source, across, 4, height, width * 4, newWidth * 4, newWidth * height);
            return Filter(wide, down, newWidth * 4, newWidth, 4, 4, newWidth * newHeight);
        }

        var tall = Filter(source, down, width * 4, width, 4, 4, width * newHeight);
        return Filter(tall, across, 4, newHeight, width * 4, newWidth * 4, newWidth * newHeight);
    }

    private static byte[] Filter(byte[] source, (int Start, double[] Weights)[] positions, int step, int lines, int lineStep, int newLineStep, int newPixels)
    {
        var result = new byte[newPixels * 4];
        for (var i = 0; i < positions.Length; i++)
        {
            var (start, weights) = positions[i];
            for (var line = 0; line < lines; line++)
            {
                double r = 0, g = 0, b = 0, a = 0;
                var at = line * lineStep + start * step;
                foreach (var weight in weights)
                {
                    var alpha = weight * source[at + 3];
                    r += alpha * source[at];
                    g += alpha * source[at + 1];
                    b += alpha * source[at + 2];
                    a += alpha;
                    at += step;
                }

                if (Math.Abs(a) < 1e-9)
                    continue;
                var to = line * newLineStep + i * step;
                result[to] = ToByte(r / a);
                result[to + 1] = ToByte(g / a);
                result[to + 2] = ToByte(b / a);
                result[to + 3] = ToByte(a);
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

    private static byte ToByte(double value) => (byte)Math.Clamp(value + 0.5, 0, 255);

    private static (int Start, double[] Weights)[] Contributions(int length, int newLength)
    {
        const double Epsilon = 1e-12;
        var factor = (double)newLength / length;
        var scale = Math.Max(1 / factor + Epsilon, 1);
        var support = scale * 2;
        var result = new (int, double[])[newLength];
        for (var i = 0; i < newLength; i++)
        {
            var center = (i + 0.5) / factor + Epsilon;
            var start = (int)Math.Max(center - support + 0.5, 0);
            var stop = (int)Math.Min(center + support + 0.5, length);
            var weights = new double[stop - start];
            for (var j = 0; j < weights.Length; j++)
            {
                weights[j] = MitchellKernel(Math.Abs((start + j - center + 0.5) / scale));
            }

            var sum = weights.Sum();
            result[i] = (start, [.. weights.Select(w => w / sum)]);
        }

        return result;
    }

    // The Mitchell-Netravali cubic with B = C = 1/3.
    private static double MitchellKernel(double x) => x switch
    {
        < 1 => (21 * x * x * x - 36 * x * x + 16) / 18,
        < 2 => (-7 * x * x * x + 36 * x * x - 60 * x + 32) / 18,
        _ => 0,
    };
}
