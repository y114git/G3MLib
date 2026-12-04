using G3MLib.DataFile.Util;
using ICSharpCode.SharpZipLib.BZip2;

namespace G3MLib.Tests;

public sealed class Bz2DecoderTests
{
    private static byte[] Compress(byte[] data)
    {
        using MemoryStream input = new(data);
        using MemoryStream output = new();
        BZip2.Compress(input, output, false, 9);
        return output.ToArray();
    }

    private static byte[] Decode(byte[] compressed)
    {
        using MemoryStream output = new();
        Bz2Decoder.Decompress(compressed, output);
        return output.ToArray();
    }

    public static TheoryData<string> Inputs => ["empty", "random", "text", "runs", "repetitive", "multiblock"];

    private static byte[] Make(string kind)
    {
        Random random = new(kind.Length);
        switch (kind)
        {
            case "empty":
                return [];
            case "random":
                var bytes = new byte[300_000];
                random.NextBytes(bytes);
                return bytes;
            case "text":
                return System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 20_000).Select(i => $"line {i % 97} of the texture page\n")));
            case "runs":
                // Runs of every length across the four-byte run-length step, including 255 and longer
                return [.. Enumerable.Range(0, 600).SelectMany(i => Enumerable.Repeat((byte)(i % 7), i % 300 + 1))];
            case "repetitive":
                // Very repetitive data makes the encoder write randomised blocks
                return [.. Enumerable.Range(0, 400_000).Select(i => (byte)(i % 3 == 0 ? 1 : 2))];
            default:
                var large = new byte[2_500_000];
                for (var i = 0; i < large.Length; i++)
                {
                    large[i] = (byte)(random.Next(4) == 0 ? random.Next(256) : i / 1000);
                }
                return large;
        }
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void DecodesWhatTheGeneralEncoderWrote(string kind)
    {
        var data = Make(kind);
        Assert.Equal(data, Decode(Compress(data)));
    }

    [Fact]
    public void CorruptDataFailsLikeTheGeneralDecoder()
    {
        var compressed = Compress(Make("text"));
        compressed[compressed.Length / 2] ^= 0x10;

        Assert.ThrowsAny<Exception>(() => Decode(compressed));
    }

    [Fact]
    public void DataAfterTheStreamIsIgnored()
    {
        var data = Make("text");
        byte[] compressed = [.. Compress(data), .. "BZh9 trailing"u8];

        Assert.Equal(data, Decode(compressed));
    }
}
