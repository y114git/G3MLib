using System.IO;

namespace G3MLib.Modding.XDelta;

/// <summary>
/// Handles patches with packed sections. The VCDiff package reads only LZMA, so a patch packed with xdelta's DJW (static Huffman) compression is rewritten into one without it.
/// The section decoder follows xdelta3-djw.h by Joshua MacDonald (Apache-2.0).
/// </summary>
internal static class PackedPatch
{
    private const int Alphabet = 256;
    private const int MaxCodeLength = 20;
    private const int LengthCodes = MaxCodeLength + 2;
    private const int MaxWindow = 1 << 26;

    private static ReadOnlySpan<byte> LengthOrder => [0, 4, 5, 6, 7, 8, 9, 10, 3, 11, 2, 12, 13, 1, 14, 15, 16, 17, 18, 19, 20];

    public static bool IsDjw(Stream patch) => IsPackedWith(1, patch);

    /// <summary>Refuses a patch that states a size no window can have: the VCDiff package takes the memory for it before it reads the section.</summary>
    public static void CheckLzmaSizes(Stream patch)
    {
        if (!IsPackedWith(2, patch)) return;
        using var reader = new BinaryReader(patch, System.Text.Encoding.UTF8, leaveOpen: true);
        patch.Position = 4;
        var flags = reader.ReadByte();
        reader.ReadByte();
        // A code table of its own is refused by the package
        if ((flags & 2) == 0)
        {
            if ((flags & 4) != 0) ReadSection(reader, ReadSize(reader));
            while (patch.Position < patch.Length)
            {
                var window = ReadWindow(reader);
                for (var i = 0; i < 3; i++)
                {
                    var start = patch.Position;
                    if ((window.Packed & (1 << i)) != 0 && window.Sizes[i] > 0) CheckedSize(ReadSize(reader));
                    patch.Position = start + window.Sizes[i];
                }
            }
        }
        patch.Position = 0;
    }

    private static bool IsPackedWith(byte compressor, Stream patch)
    {
        Span<byte> header = stackalloc byte[6];
        var read = patch.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        patch.Position = 0;
        return read == header.Length && header[..4].SequenceEqual((ReadOnlySpan<byte>)[0xD6, 0xC3, 0xC4, 0]) && (header[4] & 1) != 0 && header[5] == compressor;
    }

    /// <summary>Writes the patch without section compression.</summary>
    public static void Unpack(Stream patch, Stream output)
    {
        using var reader = new BinaryReader(patch, System.Text.Encoding.UTF8, leaveOpen: true);
        output.Write(reader.ReadBytes(4));
        var flags = reader.ReadByte();
        reader.ReadByte();
        output.WriteByte((byte)(flags & ~1));
        if ((flags & 2) != 0) throw new InvalidDataException("The patch uses its own code table, which is not supported.");
        if ((flags & 4) != 0) WriteSection(output, ReadSection(reader, ReadSize(reader)));

        while (patch.Position < patch.Length)
        {
            var window = ReadWindow(reader);
            output.WriteByte(window.Flags);
            foreach (var value in window.Source) WriteSize(output, value);
            var sections = new byte[3][];
            for (var i = 0; i < 3; i++)
            {
                sections[i] = ReadSection(reader, window.Sizes[i]);
                if ((window.Packed & (1 << i)) != 0) sections[i] = UnpackSection(sections[i]);
            }

            using var body = new MemoryStream();
            WriteSize(body, window.TargetSize);
            body.WriteByte(0);
            foreach (var section in sections) WriteSize(body, section.Length);
            body.Write(window.Checksum);
            foreach (var section in sections) body.Write(section);
            WriteSize(output, body.Length);
            body.WriteTo(output);
        }
    }

    private static Window ReadWindow(BinaryReader reader)
    {
        var flags = reader.ReadByte();
        long[] source = (flags & 3) != 0 ? [ReadSize(reader), ReadSize(reader)] : [];
        ReadSize(reader); // the length of the packed window, which follows from the sizes below
        var targetSize = ReadSize(reader);
        var packed = reader.ReadByte();
        int[] sizes = [CheckedSize(ReadSize(reader)), CheckedSize(ReadSize(reader)), CheckedSize(ReadSize(reader))];
        return new Window(flags, source, targetSize, packed, sizes, (flags & 4) != 0 ? reader.ReadBytes(4) : []);
    }

    private static byte[] UnpackSection(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        var output = new byte[CheckedSize(ReadSize(reader))];
        if (output.Length == 0) throw Corrupt();
        var bits = new BitReader(data, (int)reader.BaseStream.Position);

        var groups = bits.Read(3) + 1;
        var sectorSize = groups > 1 ? (bits.Read(5) + 1) * 5 : output.Length;

        var lengths = new byte[LengthCodes];
        var stored = bits.Read(4) + 7;
        for (var i = 0; i < stored; i++) lengths[i] = (byte)bits.Read(4);
        var codeLengths = new byte[Alphabet * groups];
        ReadRuns(bits, new Decoder(lengths), LengthOrder.ToArray(), codeLengths, Alphabet);
        var decoders = new Decoder[groups];
        for (var i = 0; i < groups; i++) decoders[i] = new Decoder(codeLengths.AsSpan(i * Alphabet, Alphabet));

        var selectors = new byte[(output.Length - 1) / sectorSize + 1];
        if (groups > 1)
        {
            var selectorLengths = new byte[groups + 1];
            var selectorOrder = new byte[groups + 1];
            for (var i = 0; i <= groups; i++)
            {
                selectorLengths[i] = (byte)bits.Read(3);
                selectorOrder[i] = (byte)i;
            }
            ReadRuns(bits, new Decoder(selectorLengths), selectorOrder, selectors, 0);
        }

        for (var i = 0; i < output.Length; i++)
        {
            var group = selectors[i / sectorSize];
            if (group >= groups) throw Corrupt();
            output[i] = (byte)decoders[group].Read(bits);
        }
        return output;
    }

    /// <summary>Reads values coded by their place in a move-to-front list, with runs of the front value. A zero of the previous group (<paramref name="previous"/> values back) is not stored again.</summary>
    private static void ReadRuns(BitReader bits, Decoder decoder, byte[] order, byte[] values, int previous)
    {
        var repeat = 0L;
        var shift = 0;
        for (var n = 0; n < values.Length;)
        {
            if (previous != 0 && n >= previous && values[n - previous] == 0)
            {
                n++;
                continue;
            }
            if (repeat > 0)
            {
                values[n++] = order[0];
                repeat--;
                continue;
            }
            var symbol = decoder.Read(bits);
            if (symbol <= 1)
            {
                if (shift > 30) throw Corrupt();
                repeat = (symbol + 1L) << shift++;
                continue;
            }
            shift = 0;
            if (symbol > order.Length) throw Corrupt();
            var value = order[symbol - 1];
            Array.Copy(order, 0, order, 1, symbol - 1);
            order[0] = value;
            values[n++] = value;
        }
        if (repeat > 0) throw Corrupt();
    }

    private static byte[] ReadSection(BinaryReader reader, long size)
    {
        var bytes = reader.ReadBytes(CheckedSize(size));
        return bytes.Length == size ? bytes : throw new EndOfStreamException();
    }

    private static void WriteSection(Stream output, byte[] bytes)
    {
        WriteSize(output, bytes.Length);
        output.Write(bytes);
    }

    private static int CheckedSize(long size) => size is >= 0 and <= MaxWindow ? (int)size : throw Corrupt();

    // VCDIFF integers are base 128, the highest digit first
    private static long ReadSize(BinaryReader reader)
    {
        var value = 0L;
        for (var i = 0; i < 9; i++)
        {
            var digit = reader.ReadByte();
            value = (value << 7) | (uint)(digit & 0x7F);
            if (digit < 0x80) return value;
        }
        throw Corrupt();
    }

    private static void WriteSize(Stream output, long value)
    {
        Span<byte> digits = stackalloc byte[10];
        var at = digits.Length;
        digits[--at] = (byte)(value & 0x7F);
        while ((value >>= 7) != 0) digits[--at] = (byte)(value & 0x7F | 0x80);
        output.Write(digits[at..]);
    }

    private static InvalidDataException Corrupt() => new("Failed to apply patch: corrupt patch.");

    /// <summary>What stands before the three sections of a window. <paramref name="Source"/> is the size and position of the part it copies from, if any.</summary>
    private sealed record Window(byte Flags, long[] Source, long TargetSize, byte Packed, int[] Sizes, byte[] Checksum);

    private sealed class BitReader(byte[] data, int position)
    {
        private int _mask = 0x100;
        private int _byte;

        public int ReadBit()
        {
            if (_mask == 0x100)
            {
                if (position == data.Length) throw new EndOfStreamException();
                _byte = data[position++];
                _mask = 1;
            }
            var bit = (_byte & _mask) != 0 ? 1 : 0;
            _mask <<= 1;
            return bit;
        }

        public int Read(int count)
        {
            var value = 0;
            while (count-- > 0) value = value << 1 | ReadBit();
            return value;
        }
    }

    // A canonical Huffman code: the code length of each symbol is all it needs
    private sealed class Decoder
    {
        private readonly int[] _counts = new int[MaxCodeLength + 1];
        private readonly byte[] _symbols;

        public Decoder(ReadOnlySpan<byte> lengths)
        {
            var symbols = new List<byte>(lengths.Length);
            for (var length = 1; length <= MaxCodeLength; length++)
            {
                for (var i = 0; i < lengths.Length; i++)
                {
                    if (lengths[i] != length) continue;
                    symbols.Add((byte)i);
                    _counts[length]++;
                }
            }
            _symbols = [.. symbols];
        }

        public int Read(BitReader bits)
        {
            int code = 0, first = 0, index = 0;
            for (var length = 1; length <= MaxCodeLength; length++)
            {
                code |= bits.ReadBit();
                var count = _counts[length];
                if (code - first < count) return _symbols[index + code - first];
                index += count;
                first = (first + count) << 1;
                code <<= 1;
            }
            throw Corrupt();
        }
    }
}
