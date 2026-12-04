using System.Buffers;
using System.IO;
using ICSharpCode.SharpZipLib.BZip2;

namespace G3MLib.DataFile.Util;

/// <summary>
/// bzip2 decoder for texture data, several times faster than the general one. Every block CRC and the stream CRC
/// are checked; on a mismatch or anything unusual the output is reset and the general decoder runs instead, so
/// the result is always the same as before.
/// </summary>
internal static partial class Bz2Decoder
{
    private const int GroupSize = 50;
    private const int MaxGroups = 6;
    private const int MaxAlphaSize = 258;
    private const int MaxCodeLength = 20;
    private const int MaxSelectors = 18002;
    private const int FastBits = 10;

    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void Decompress(byte[] input, MemoryStream output)
    {
        var start = output.Length;
        try
        {
            if (TryDecompress(input, output))
            {
                return;
            }
        }
        catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            // Malformed or unusual input: the general decoder below decides
        }
        output.SetLength(start);
        output.Position = start;
        using MemoryStream compressed = new(input, writable: false);
        BZip2.Decompress(compressed, output, false);
    }

    private static bool TryDecompress(byte[] input, MemoryStream output)
    {
        BitReader reader = new(input);
        if (reader.Bits(8) != 'B' || reader.Bits(8) != 'Z' || reader.Bits(8) != 'h')
        {
            return false;
        }
        var level = (int)reader.Bits(8) - '0';
        if (level is < 1 or > 9)
        {
            return false;
        }
        var blockSize = level * 100000;
        var tt = ArrayPool<uint>.Shared.Rent(blockSize);
        var outBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            uint combined = 0;
            while (true)
            {
                var magicHigh = reader.Bits(24);
                var magicLow = reader.Bits(24);
                if (magicHigh == 0x314159 && magicLow == 0x265359)
                {
                    var expected = reader.Bits(32);
                    if (!DecodeBlock(ref reader, tt, blockSize, outBuffer, output, out var crc) || crc != expected)
                    {
                        return false;
                    }
                    combined = ((combined << 1) | (combined >> 31)) ^ crc;
                }
                else if (magicHigh == 0x177245 && magicLow == 0x385090)
                {
                    // Data after the first stream is ignored, as the general decoder does
                    return reader.Bits(32) == combined;
                }
                else
                {
                    return false;
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(tt);
            ArrayPool<byte>.Shared.Return(outBuffer);
        }
    }

    private static bool DecodeBlock(ref BitReader reader, uint[] tt, int blockSize, byte[] outBuffer, MemoryStream output, out uint blockCrc)
    {
        blockCrc = 0;
        // SharpZipLib's encoder still writes randomised blocks for very repetitive data
        var randomised = reader.Bits(1) != 0;
        var origPtr = (int)reader.Bits(24);
        Span<byte> seqToUnseq = stackalloc byte[256];
        var inUse = ReadUsedBytes(ref reader, seqToUnseq);
        if (inUse == 0)
        {
            return false;
        }
        var groups = (int)reader.Bits(3);
        var selectorCount = (int)reader.Bits(15);
        if (groups is < 2 or > MaxGroups || selectorCount < 1)
        {
            return false;
        }
        var selectors = ArrayPool<byte>.Shared.Rent(Math.Min(selectorCount, MaxSelectors));
        try
        {
            var kept = ReadSelectors(ref reader, groups, selectorCount, selectors);
            if (kept == 0 || ReadTables(ref reader, groups, inUse + 2) is not { } tables)
            {
                return false;
            }
            var count = DecodeSymbols(ref reader, tables, selectors.AsSpan(0, kept), seqToUnseq[..inUse], tt, blockSize);
            if (count <= origPtr)
            {
                return false;
            }
            blockCrc = WriteBlock(tt, count, origPtr, randomised, outBuffer, output);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(selectors);
        }
    }

    // The byte values the block uses, in order; symbols index into this list
    private static int ReadUsedBytes(ref BitReader reader, Span<byte> seqToUnseq)
    {
        var inUse = 0;
        var used16 = reader.Bits(16);
        for (var i = 0; i < 16; i++)
        {
            if ((used16 & (0x8000u >> i)) == 0)
            {
                continue;
            }
            var bits = reader.Bits(16);
            for (var j = 0; j < 16; j++)
            {
                if ((bits & (0x8000u >> j)) != 0)
                {
                    seqToUnseq[inUse++] = (byte)(i * 16 + j);
                }
            }
        }
        return inUse;
    }

    // Table choice per group of 50 symbols, move-to-front coded in unary. Returns 0 for invalid input.
    private static int ReadSelectors(ref BitReader reader, int groups, int selectorCount, byte[] selectors)
    {
        Span<byte> order = stackalloc byte[MaxGroups];
        for (var i = 0; i < groups; i++)
        {
            order[i] = (byte)i;
        }
        var kept = 0;
        for (var i = 0; i < selectorCount; i++)
        {
            var j = 0;
            while (reader.Bits(1) != 0)
            {
                if (++j >= groups)
                {
                    return 0;
                }
            }
            var value = order[j];
            order[..j].CopyTo(order[1..]);
            order[0] = value;
            // Like bzip2 1.0.8: selectors past the limit are read and dropped
            if (kept < MaxSelectors)
            {
                selectors[kept++] = value;
            }
        }
        return kept;
    }

    // Code lengths are delta coded from a 5-bit start; null for invalid input
    private static HuffmanTable[]? ReadTables(ref BitReader reader, int groups, int alphaSize)
    {
        var tables = new HuffmanTable[groups];
        Span<byte> lengths = stackalloc byte[MaxAlphaSize];
        for (var t = 0; t < groups; t++)
        {
            var current = (int)reader.Bits(5);
            for (var i = 0; i < alphaSize; i++)
            {
                while (true)
                {
                    if (current is < 1 or > MaxCodeLength)
                    {
                        return null;
                    }
                    if (reader.Bits(1) == 0)
                    {
                        break;
                    }
                    current += reader.Bits(1) == 0 ? 1 : -1;
                }
                lengths[i] = (byte)current;
            }
            tables[t] = new HuffmanTable(lengths[..alphaSize]);
        }
        return tables;
    }

    // Huffman symbols to bytes: move-to-front decoding and the RUNA/RUNB zero runs, straight into tt, then the
    // links of the inverse BWT. Returns the block length, or -1 for invalid input.
    private static int DecodeSymbols(ref BitReader reader, HuffmanTable[] tables, ReadOnlySpan<byte> selectors, ReadOnlySpan<byte> seqToUnseq, uint[] tt, int blockSize)
    {
        Span<byte> mtf = stackalloc byte[256];
        for (var i = 0; i < 256; i++)
        {
            mtf[i] = (byte)i;
        }
        Span<int> counts = stackalloc int[256];
        counts.Clear();
        var endOfBlock = seqToUnseq.Length + 1;
        var count = 0;
        var table = tables[selectors[0]];
        var selectorIndex = 1;
        var groupLeft = GroupSize;
        var run = 0;
        var weight = 1;
        while (true)
        {
            if (groupLeft == 0)
            {
                if (selectorIndex >= selectors.Length)
                {
                    return -1;
                }
                table = tables[selectors[selectorIndex++]];
                groupLeft = GroupSize;
            }
            groupLeft--;
            var symbol = table.Decode(ref reader);
            if (symbol <= 1)
            {
                run += weight << symbol;
                weight <<= 1;
                if (run > blockSize)
                {
                    return -1;
                }
                continue;
            }
            if (run > 0)
            {
                if (count + run > blockSize)
                {
                    return -1;
                }
                var b = seqToUnseq[mtf[0]];
                counts[b] += run;
                tt.AsSpan(count, run).Fill(b);
                count += run;
                run = 0;
                weight = 1;
            }
            if (symbol == endOfBlock)
            {
                LinkPositions(tt, count, counts);
                return count;
            }
            if (symbol > endOfBlock || count >= blockSize)
            {
                return -1;
            }
            var index = symbol - 1;
            var moved = mtf[index];
            mtf[..index].CopyTo(mtf[1..]);
            mtf[0] = moved;
            var value = seqToUnseq[moved];
            counts[value]++;
            tt[count++] = value;
        }
    }

    // Inverse BWT: the high 24 bits of each entry link to the next position, the low 8 bits keep the byte
    private static void LinkPositions(uint[] tt, int count, ReadOnlySpan<int> counts)
    {
        Span<int> starts = stackalloc int[256];
        var sum = 0;
        for (var i = 0; i < 256; i++)
        {
            starts[i] = sum;
            sum += counts[i];
        }
        for (var i = 0; i < count; i++)
        {
            var b = (int)(tt[i] & 0xFF);
            tt[starts[b]++] |= (uint)i << 8;
        }
    }

    // Follows the links, undoes randomisation and the initial run-length step (four equal bytes, then a repeat
    // count), writes the bytes and returns their CRC
    private static uint WriteBlock(uint[] tt, int count, int origPtr, bool randomised, byte[] outBuffer, MemoryStream output)
    {
        var crc = 0xFFFFFFFFu;
        var crcTable = CrcTable;
        var randomNumbers = RandomNumbers;
        var randomLeft = 0;
        var randomIndex = 0;
        var position = tt[origPtr] >> 8;
        var last = -1;
        var same = 0;
        var used = 0;
        for (var k = 0; k < count; k++)
        {
            position = tt[position];
            var b = (byte)position;
            position >>= 8;
            if (randomised)
            {
                if (randomLeft == 0)
                {
                    randomLeft = randomNumbers[randomIndex];
                    randomIndex = (randomIndex + 1) & 511;
                }
                if (--randomLeft == 1)
                {
                    b ^= 1;
                }
            }
            var repeat = 1;
            if (same == 4)
            {
                repeat = b;
                b = (byte)last;
                same = 0;
            }
            else if (b == last)
            {
                same++;
            }
            else
            {
                same = 1;
                last = b;
            }
            for (var r = 0; r < repeat; r++)
            {
                if (used == outBuffer.Length)
                {
                    output.Write(outBuffer, 0, used);
                    used = 0;
                }
                outBuffer[used++] = b;
                crc = (crc << 8) ^ crcTable[(crc >> 24) ^ b];
            }
        }
        output.Write(outBuffer, 0, used);
        return ~crc;
    }
}
