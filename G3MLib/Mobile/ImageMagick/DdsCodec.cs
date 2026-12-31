using System.Buffers.Binary;
using System.Numerics;

namespace ImageMagick;

/// <summary>Reads and writes DDS files: uncompressed 32-bit and DXT1, DXT3 and DXT5 on reading, DXT5 with a full mipmap chain on writing.</summary>
internal static class DdsCodec
{
    private const uint Magic = 0x20534444; // "DDS "
    private const uint FourCcDxt1 = 0x31545844;
    private const uint FourCcDxt3 = 0x33545844;
    private const uint FourCcDxt5 = 0x35545844;
    private const int HeaderSize = 128;

    public static bool IsDds(ReadOnlySpan<byte> data) => data.Length >= HeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic;

    public static (int Width, int Height) ReadSize(ReadOnlySpan<byte> data)
    {
        if (!IsDds(data))
            throw new MagickException("The data is not a DDS picture.");
        var height = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        var width = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        if (width == 0 || height == 0 || (ulong)width * height > (ulong)Array.MaxLength / 4)
            throw new MagickException("The DDS picture has no usable size.");
        return ((int)width, (int)height);
    }

    // Reads the first mipmap level only.
    public static (int Width, int Height, byte[] Rgba) Decode(ReadOnlySpan<byte> data)
    {
        var (width, height) = ReadSize(data);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data[80..]);
        var body = data[HeaderSize..];

        if ((flags & 0x4) != 0)
        {
            var fourCc = BinaryPrimitives.ReadUInt32LittleEndian(data[84..]);
            if (fourCc is not (FourCcDxt1 or FourCcDxt3 or FourCcDxt5))
                throw new NotSupportedException($"The DDS compression '{FourCcName(fourCc)}' is not available on Android.");
            RequireLength(body, BlockCount(width, height) * (fourCc == FourCcDxt1 ? 8L : 16L));
            var rgba = new byte[width * height * 4];
            DecodeBlocks(body, width, height, fourCc, rgba);
            return (width, height, rgba);
        }

        var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[88..]);
        if (bits != 32)
            throw new NotSupportedException($"A DDS picture with {bits} bits per pixel is not available on Android.");
        RequireLength(body, width * height * 4L);
        var plain = new byte[width * height * 4];
        DecodeUncompressed(data, body, width, height, plain);
        return (width, height, plain);
    }

    // Checked before the pixels get their memory, so a wrong size in a small file cannot take all of it
    private static void RequireLength(ReadOnlySpan<byte> body, long length)
    {
        if (body.Length < length)
            throw new MagickException("The DDS picture is cut short.");
    }

    // What ImageMagick writes by default for a picture with alpha: DXT5, with the whole mipmap chain down to 1x1.
    public static byte[] Encode(int width, int height, byte[] rgba)
    {
        var levels = BitOperations.Log2((uint)Math.Max(width, height)) + 1;
        long total = HeaderSize;
        for (int w = width, h = height, i = 0; i < levels; i++, w = Math.Max(1, w / 2), h = Math.Max(1, h / 2))
            total += BlockCount(w, h) * 16L;
        if (total > Array.MaxLength)
            throw new MagickException("The picture is too large for a DDS file.");

        var output = new byte[total];
        WriteHeader(output, width, height, levels);
        var offset = HeaderSize;
        var level = rgba;
        var levelWidth = width;
        var levelHeight = height;
        Span<byte> pixels = stackalloc byte[64];
        for (var i = 0; i < levels; i++)
        {
            var blocksAcross = (levelWidth + 3) / 4;
            var blocksDown = (levelHeight + 3) / 4;
            for (var by = 0; by < blocksDown; by++)
            {
                for (var bx = 0; bx < blocksAcross; bx++)
                {
                    // A block that hangs over the edge repeats the edge pixels.
                    for (var py = 0; py < 4; py++)
                    {
                        for (var px = 0; px < 4; px++)
                        {
                            var x = Math.Min(levelWidth - 1, bx * 4 + px);
                            var y = Math.Min(levelHeight - 1, by * 4 + py);
                            level.AsSpan((y * levelWidth + x) * 4, 4).CopyTo(pixels[((py * 4 + px) * 4)..]);
                        }
                    }

                    EncodeBlock(pixels, output.AsSpan(offset, 16));
                    offset += 16;
                }
            }

            if (i == levels - 1)
                break;
            var nextWidth = Math.Max(1, levelWidth / 2);
            var nextHeight = Math.Max(1, levelHeight / 2);
            level = Resampler.Halve(level, levelWidth, levelHeight, nextWidth, nextHeight);
            levelWidth = nextWidth;
            levelHeight = nextHeight;
        }

        return output;
    }

    private static int BlockCount(int width, int height) => (width + 3) / 4 * ((height + 3) / 4);

    private static void WriteHeader(byte[] output, int width, int height, int levels)
    {
        // DDSD_CAPS, HEIGHT, WIDTH, PIXELFORMAT and LINEARSIZE, and MIPMAPCOUNT when there is more than one level.
        var flags = 0x1007u | 0x80000u | (levels > 1 ? 0x20000u : 0u);
        var caps = levels > 1 ? 0x401008u : 0x1000u;
        Span<byte> header = output;
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 124);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], flags);
        BinaryPrimitives.WriteUInt32LittleEndian(header[12..], (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], (uint)BlockCount(width, height) * 16);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..], (uint)levels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[76..], 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header[80..], 0x4);
        BinaryPrimitives.WriteUInt32LittleEndian(header[84..], FourCcDxt5);
        BinaryPrimitives.WriteUInt32LittleEndian(header[108..], caps);
    }

    // A block holds 16 RGBA pixels (64 bytes). Alpha is fitted between its smallest and largest value, color between the farthest pair of visible pixels.
    private static void EncodeBlock(ReadOnlySpan<byte> pixels, Span<byte> block)
    {
        EncodeAlpha(pixels, block);
        EncodeColor(pixels, block);
    }

    private static void EncodeAlpha(ReadOnlySpan<byte> pixels, Span<byte> block)
    {
        int minAlpha = 255, maxAlpha = 0;
        for (var i = 0; i < 16; i++)
        {
            minAlpha = Math.Min(minAlpha, pixels[i * 4 + 3]);
            maxAlpha = Math.Max(maxAlpha, pixels[i * 4 + 3]);
        }

        Span<int> alphas = stackalloc int[8];
        alphas[0] = maxAlpha;
        alphas[1] = minAlpha;
        for (var i = 2; i < 8; i++)
            alphas[i] = ((8 - i) * maxAlpha + (i - 1) * minAlpha) / 7;
        block[0] = (byte)maxAlpha;
        block[1] = (byte)minAlpha;
        ulong alphaBits = 0;
        for (var i = 0; i < 16; i++)
            alphaBits |= (ulong)Nearest(alphas, pixels[i * 4 + 3]) << (3 * i);
        for (var i = 0; i < 6; i++)
            block[2 + i] = (byte)(alphaBits >> (8 * i));
    }

    private static void EncodeColor(ReadOnlySpan<byte> pixels, Span<byte> block)
    {
        // Clear pixels say nothing about the color, so they stay out of the fit unless the whole block is clear.
        var anyVisible = false;
        for (var i = 0; i < 16; i++)
            anyVisible |= pixels[i * 4 + 3] != 0;
        var first = 0;
        var second = 0;
        var maxDistance = -1;
        for (var i = 0; i < 16; i++)
        {
            if (anyVisible && pixels[i * 4 + 3] == 0)
                continue;
            if (maxDistance < 0)
            {
                first = second = i;
                maxDistance = 0;
            }

            var r0 = pixels[i * 4];
            var g0 = pixels[i * 4 + 1];
            var b0 = pixels[i * 4 + 2];
            for (var j = i + 1; j < 16; j++)
            {
                if (anyVisible && pixels[j * 4 + 3] == 0)
                    continue;
                var dr = r0 - pixels[j * 4];
                var dg = g0 - pixels[j * 4 + 1];
                var db = b0 - pixels[j * 4 + 2];
                var distance = dr * dr + dg * dg + db * db;
                if (distance > maxDistance)
                    (first, second, maxDistance) = (i, j, distance);
            }
        }

        var color0 = To565(pixels[first * 4], pixels[first * 4 + 1], pixels[first * 4 + 2]);
        var color1 = To565(pixels[second * 4], pixels[second * 4 + 1], pixels[second * 4 + 2]);
        if (color0 < color1)
            (color0, color1) = (color1, color0);
        BinaryPrimitives.WriteUInt16LittleEndian(block[8..], color0);
        BinaryPrimitives.WriteUInt16LittleEndian(block[10..], color1);

        Span<int> palette = stackalloc int[12];
        From565(color0, palette[0..3]);
        From565(color1, palette[3..6]);
        for (var c = 0; c < 3; c++)
        {
            palette[6 + c] = (2 * palette[c] + palette[3 + c]) / 3;
            palette[9 + c] = (palette[c] + 2 * palette[3 + c]) / 3;
        }

        uint colorBits = 0;
        for (var i = 0; i < 16; i++)
        {
            var best = 0;
            var bestDistance = int.MaxValue;
            for (var p = 0; p < 4; p++)
            {
                var distance = 0;
                for (var c = 0; c < 3; c++)
                {
                    var d = pixels[i * 4 + c] - palette[p * 3 + c];
                    distance += d * d;
                }

                if (distance < bestDistance)
                    (best, bestDistance) = (p, distance);
            }

            colorBits |= (uint)best << (2 * i);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(block[12..], colorBits);
    }

    private static int Nearest(ReadOnlySpan<int> values, int target)
    {
        var best = 0;
        var bestDistance = int.MaxValue;
        for (var i = 0; i < values.Length; i++)
        {
            var distance = Math.Abs(values[i] - target);
            if (distance < bestDistance)
                (best, bestDistance) = (i, distance);
        }

        return best;
    }

    private static ushort To565(int red, int green, int blue) =>
        (ushort)(((red * 31 + 127) / 255 << 11) | ((green * 63 + 127) / 255 << 5) | ((blue * 31 + 127) / 255));

    private static void From565(ushort color, Span<int> rgb)
    {
        var red = color >> 11;
        var green = (color >> 5) & 0x3F;
        var blue = color & 0x1F;
        rgb[0] = (red << 3) | (red >> 2);
        rgb[1] = (green << 2) | (green >> 4);
        rgb[2] = (blue << 3) | (blue >> 2);
    }

    private static string FourCcName(uint value) =>
        new([(char)(value & 0xFF), (char)((value >> 8) & 0xFF), (char)((value >> 16) & 0xFF), (char)((value >> 24) & 0xFF)]);

    private static void DecodeUncompressed(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body, int width, int height, byte[] rgba)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header[80..]);
        var red = BinaryPrimitives.ReadUInt32LittleEndian(header[92..]);
        var green = BinaryPrimitives.ReadUInt32LittleEndian(header[96..]);
        var blue = BinaryPrimitives.ReadUInt32LittleEndian(header[100..]);
        var alpha = (flags & 0x1) != 0 ? BinaryPrimitives.ReadUInt32LittleEndian(header[104..]) : 0;
        if (red == 0 && green == 0 && blue == 0)
            (red, green, blue) = (0x00FF0000, 0x0000FF00, 0x000000FF);

        for (var i = 0; i < width * height; i++)
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(body[(i * 4)..]);
            rgba[i * 4] = Channel(value, red);
            rgba[i * 4 + 1] = Channel(value, green);
            rgba[i * 4 + 2] = Channel(value, blue);
            rgba[i * 4 + 3] = alpha == 0 ? (byte)255 : Channel(value, alpha);
        }
    }

    // The value under a mask, scaled to 8 bits.
    private static byte Channel(uint value, uint mask)
    {
        if (mask == 0)
            return 0;
        var shift = BitOperations.TrailingZeroCount(mask);
        var max = mask >> shift;
        return (byte)((ulong)((value & mask) >> shift) * 255 / max);
    }

    private static void DecodeBlocks(ReadOnlySpan<byte> body, int width, int height, uint fourCc, byte[] rgba)
    {
        var blockSize = fourCc == FourCcDxt1 ? 8 : 16;
        var blocksAcross = (width + 3) / 4;
        var blocksDown = (height + 3) / 4;

        Span<byte> pixels = stackalloc byte[64];
        for (var by = 0; by < blocksDown; by++)
        {
            for (var bx = 0; bx < blocksAcross; bx++)
            {
                DecodeBlock(body.Slice((by * blocksAcross + bx) * blockSize, blockSize), fourCc, pixels);
                for (var py = 0; py < 4 && by * 4 + py < height; py++)
                {
                    for (var px = 0; px < 4 && bx * 4 + px < width; px++)
                        pixels.Slice((py * 4 + px) * 4, 4).CopyTo(rgba.AsSpan(((by * 4 + py) * width + bx * 4 + px) * 4));
                }
            }
        }
    }

    private static void DecodeBlock(ReadOnlySpan<byte> block, uint fourCc, Span<byte> pixels)
    {
        var colors = fourCc == FourCcDxt1 ? block : block[8..];
        var color0 = BinaryPrimitives.ReadUInt16LittleEndian(colors);
        var color1 = BinaryPrimitives.ReadUInt16LittleEndian(colors[2..]);
        Span<int> p0 = stackalloc int[3];
        Span<int> p1 = stackalloc int[3];
        From565(color0, p0);
        From565(color1, p1);

        // DXT1 with the first color not above the second has three colors and a clear fourth; DXT3 and DXT5 always use four colors.
        var fourColors = fourCc != FourCcDxt1 || color0 > color1;
        Span<byte> palette = stackalloc byte[16];
        for (var c = 0; c < 3; c++)
        {
            palette[c] = (byte)p0[c];
            palette[4 + c] = (byte)p1[c];
            palette[8 + c] = (byte)(fourColors ? (2 * p0[c] + p1[c]) / 3 : (p0[c] + p1[c]) / 2);
            palette[12 + c] = fourColors ? (byte)((p0[c] + 2 * p1[c]) / 3) : (byte)0;
        }

        palette[3] = palette[7] = palette[11] = 255;
        palette[15] = fourColors ? (byte)255 : (byte)0;

        var bits = BinaryPrimitives.ReadUInt32LittleEndian(colors[4..]);
        for (var i = 0; i < 16; i++)
            palette.Slice((int)((bits >> (2 * i)) & 3) * 4, 4).CopyTo(pixels[(i * 4)..]);

        if (fourCc == FourCcDxt3)
        {
            for (var i = 0; i < 16; i++)
                pixels[i * 4 + 3] = (byte)(((block[i / 2] >> ((i & 1) * 4)) & 0xF) * 17);
        }
        else if (fourCc == FourCcDxt5)
        {
            int a0 = block[0], a1 = block[1];
            Span<int> alphas = stackalloc int[8];
            alphas[0] = a0;
            alphas[1] = a1;
            for (var i = 2; i < 8; i++)
            {
                alphas[i] = a0 > a1
                    ? ((8 - i) * a0 + (i - 1) * a1) / 7
                    : i < 6 ? ((6 - i) * a0 + (i - 1) * a1) / 5 : i == 6 ? 0 : 255;
            }

            ulong alphaBits = 0;
            for (var i = 0; i < 6; i++)
                alphaBits |= (ulong)block[2 + i] << (8 * i);
            for (var i = 0; i < 16; i++)
                pixels[i * 4 + 3] = (byte)alphas[(int)((alphaBits >> (3 * i)) & 7)];
        }
    }
}
