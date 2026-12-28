using System.IO;

namespace ImageMagick;

/// <summary>Writes pictures as a GIF. Each frame has its own palette, so a frame of at most 255 colors keeps them exactly.</summary>
internal static class GifEncoder
{
    private const int Clear = 256;
    private const int End = 257;
    private const int MaxCodes = 4096;

    public static byte[] Encode(IReadOnlyList<(int Width, int Height, byte[] Rgba, IMagickImage<byte> Image)> frames)
    {
        if (frames.Any(frame => frame.Rgba.Length == 0))
            throw new MagickException("The picture has no pixels to write.");
        var width = frames.Max(frame => frame.Width);
        var height = frames.Max(frame => frame.Height);
        if (width > ushort.MaxValue || height > ushort.MaxValue)
            throw new MagickException("The picture is too large for a GIF file.");

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("GIF89a"u8);
        writer.Write((ushort)width);
        writer.Write((ushort)height);
        writer.Write([(byte)0x70, (byte)0, (byte)0]); // 8 bits per color, no shared palette
        var runs = frames[0].Image.AnimationIterations;
        if (frames.Count > 1 && runs != 1)
        {
            writer.Write([(byte)0x21, (byte)0xFF, (byte)11]);
            writer.Write("NETSCAPE2.0"u8);
            writer.Write([(byte)3, (byte)1]);
            // The file counts the repeats after the first run; 0 repeats forever
            writer.Write((ushort)Math.Min(ushort.MaxValue, Math.Max(1, runs) - 1));
            writer.Write((byte)0);
        }

        foreach (var (frameWidth, frameHeight, rgba, image) in frames)
        {
            var (palette, indexes) = Quantize(rgba);
            writer.Write([(byte)0x21, (byte)0xF9, (byte)4, (byte)((int)image.GifDisposeMethod << 2 | 1)]);
            writer.Write((ushort)Math.Min(ushort.MaxValue, image.AnimationDelay));
            writer.Write([(byte)0, (byte)0, (byte)0x2C]); // index 0 is the clear color
            writer.Write(0); // at the top left corner
            writer.Write((ushort)frameWidth);
            writer.Write((ushort)frameHeight);
            writer.Write((byte)0x87); // an own palette of 256 colors
            writer.Write(palette);
            WritePixels(writer, indexes);
        }

        writer.Write((byte)0x3B);
        writer.Flush();
        return stream.ToArray();
    }

    // A pixel is clear or opaque in a GIF; ImageMagick puts the limit at half.
    private static (byte[] Palette, byte[] Indexes) Quantize(byte[] rgba)
    {
        var counts = new Dictionary<int, int>();
        for (var i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i + 3] >= 128)
                System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(counts, Color(rgba, i), out _)++;
        }

        var palette = new byte[256 * 3];
        var indexOf = new Dictionary<int, byte>(counts.Count);
        var index = 0;
        foreach (var box in Split([.. counts.Keys], 255))
        {
            index++;
            var total = 0L;
            var sums = new long[3];
            foreach (var color in box)
            {
                indexOf[color] = (byte)index;
                total += counts[color];
                for (var c = 0; c < 3; c++)
                    sums[c] += (long)Channel(color, c) * counts[color];
            }

            for (var c = 0; c < 3; c++)
                palette[index * 3 + c] = (byte)((sums[c] + total / 2) / total);
        }

        var indexes = new byte[rgba.Length / 4];
        for (var i = 0; i < indexes.Length; i++)
            indexes[i] = rgba[i * 4 + 3] >= 128 ? indexOf[Color(rgba, i * 4)] : (byte)0;
        return (palette, indexes);
    }

    // Median cut: the box with the widest channel is halved along that channel until there are enough boxes.
    private static List<int[]> Split(int[] colors, int limit)
    {
        if (colors.Length <= limit)
            return [.. colors.Select(color => new[] { color })];

        var boxes = new PriorityQueue<(int[] Colors, int Channel), int>();
        Add(colors);
        while (boxes.Count < limit)
        {
            var (box, channel) = boxes.Dequeue();
            Array.Sort(box, (a, b) => Channel(a, channel).CompareTo(Channel(b, channel)));
            Add(box[..(box.Length / 2)]);
            Add(box[(box.Length / 2)..]);
        }

        return [.. boxes.UnorderedItems.Select(item => item.Element.Colors)];

        void Add(int[] box)
        {
            var (range, channel) = Enumerable.Range(0, 3).Select(c => (Range: box.Max(color => Channel(color, c)) - box.Min(color => Channel(color, c)), Channel: c)).MaxBy(item => item.Range);
            boxes.Enqueue((box, channel), -range);
        }
    }

    private static void WritePixels(BinaryWriter writer, byte[] indexes)
    {
        writer.Write((byte)8);
        var output = new List<byte>(indexes.Length / 2);
        var bits = 0;
        var bitCount = 0;
        var codeSize = 9;
        var codes = new Dictionary<int, int>(MaxCodes);
        Emit(Clear);
        var prefix = (int)indexes[0];
        foreach (var index in indexes.AsSpan(1))
        {
            var key = prefix << 8 | index;
            if (codes.TryGetValue(key, out var code))
            {
                prefix = code;
                continue;
            }

            Emit(prefix);
            var next = End + 1 + codes.Count;
            if (next < MaxCodes)
            {
                codes.Add(key, next);
                if (next == 1 << codeSize)
                    codeSize++;
            }
            else
            {
                Emit(Clear);
                codes.Clear();
                codeSize = 9;
            }

            prefix = index;
        }

        Emit(prefix);
        // The reader has added one code more by now
        if (End + 1 + codes.Count == 1 << codeSize && codeSize < 12)
            codeSize++;
        Emit(End);
        if (bitCount > 0)
            output.Add((byte)bits);

        foreach (var block in output.Chunk(255))
        {
            writer.Write((byte)block.Length);
            writer.Write(block);
        }

        writer.Write((byte)0);

        void Emit(int code)
        {
            bits |= code << bitCount;
            for (bitCount += codeSize; bitCount >= 8; bitCount -= 8, bits >>= 8)
                output.Add((byte)bits);
        }
    }

    private static int Color(byte[] rgba, int at) => rgba[at] << 16 | rgba[at + 1] << 8 | rgba[at + 2];

    private static int Channel(int color, int channel) => color >> (16 - channel * 8) & 0xFF;
}
