using System.Text;
using G3MLib.DataFile.Util;

namespace G3MLib.Tests;

public sealed class QoiConverterTests
{
    [Fact("QoiConverterTests.cs", 11)]
    public void QoiRoundTripPreservesRunsColorsAndSmallDeltas()
    {
        GMImage image = new(80, 1);
        var pixels = image.GetRawImageData();
        SetPixel(pixels, 0, 0, 0, 0, 255);
        SetPixel(pixels, 1, 1, 1, 1, 255);
        SetPixel(pixels, 2, 17, 1, 1, 255);
        SetPixel(pixels, 3, 20, 4, 4, 255);
        SetPixel(pixels, 4, 20, 4, 4, 254);
        SetPixel(pixels, 5, 0, 0, 0, 255);
        for (var index = 6; index < 80; index++)
        {
            SetPixel(pixels, index, 0, 0, 0, 255);
        }
        var expected = pixels.ToArray();

        var encoded = QoiConverter.GetArrayFromImage(image);
        using MemoryStream stream = new(encoded);
        var decodedFromStream = QoiConverter.GetImageFromStream(stream);
        var decodedFromSpan = QoiConverter.GetImageFromSpan(encoded, out var length);

        Assert.Equal(encoded.Length, length);
        Assert.Equal(expected, decodedFromStream.GetRawImageData().ToArray());
        Assert.Equal(expected, decodedFromSpan.GetRawImageData().ToArray());
        Assert.Equal(expected, GMImage.FromQoi(encoded).ConvertToRawBgra().GetRawImageData().ToArray());
        Assert.Equal(GMImage.ImageFormat.Qoi, image.ConvertToQoi().Format);
    }

    [Fact("QoiConverterTests.cs", 42)]
    public void QoiReaderRejectsTruncatedInvalidAndInconsistentInput()
    {
        Assert.Throws<IOException>(() => QoiConverter.GetImageFromSpan(new byte[QoiConverter.HeaderSize - 1]));

        var invalidMagic = new byte[QoiConverter.HeaderSize];
        Assert.Throws<InvalidDataException>(() => QoiConverter.GetImageFromSpan(invalidMagic));

        var invalidLength = "fioq\x01\x00\x01\x00\x01\x00\x00\x00"u8.ToArray();
        Assert.Throws<IOException>(() => QoiConverter.GetImageFromSpan(invalidLength));
    }

    [Fact("QoiConverterTests.cs", 55)]
    public void ImageFormatConversionsPreservePixelsAndSerializedBytes()
    {
        GMImage source = new(2, 2);
        var pixels = source.GetRawImageData();
        SetPixel(pixels, 0, 1, 2, 3, 4);
        SetPixel(pixels, 1, 5, 6, 7, 8);
        SetPixel(pixels, 2, 9, 10, 11, 12);
        SetPixel(pixels, 3, 13, 14, 15, 16);
        var expected = pixels.ToArray();

        var png = source.ConvertToPng();
        var bz2Qoi = source.ConvertToBz2Qoi();
        Assert.Equal(GMImage.ImageFormat.Png, png.Format);
        Assert.Equal(GMImage.ImageFormat.Bz2Qoi, bz2Qoi.Format);
        Assert.Equal(expected, png.ConvertToRawBgra().GetRawImageData().ToArray());
        Assert.Equal(expected, bz2Qoi.ConvertToRawBgra().GetRawImageData().ToArray());

        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            bz2Qoi.WriteToBinaryWriter(writer, gm2022_5: true);
        }
        Assert.Equal(bz2Qoi.ToSpan(gm2022_5: true).ToArray(), stream.ToArray());

        using MemoryStream pngStream = new();
        png.SavePng(pngStream);
        var parsedPng = GMImage.FromPng(pngStream.ToArray(), verifyHeader: true);
        Assert.Equal(expected, parsedPng.ConvertToRawBgra().GetRawImageData().ToArray());
    }

    [Fact("QoiConverterTests.cs", 86)]
    public void BinaryImageReaderRecognizesGameMakerStoredFormats()
    {
        GMImage source = new(2, 2);
        var png = source.ConvertToPng();
        var qoi = source.ConvertToQoi();
        var bz2Qoi = source.ConvertToBz2Qoi();
        var dds = source.ConvertToDds();

        Assert.Equal(GMImage.ImageFormat.Png, ReadStoredImage(png.ToSpan().ToArray()).Format);
        Assert.Equal(GMImage.ImageFormat.Qoi, ReadStoredImage(qoi.ToSpan().ToArray()).Format);
        Assert.Equal(GMImage.ImageFormat.Bz2Qoi, ReadStoredImage(bz2Qoi.ToSpan(gm2022_5: true).ToArray(), gm2022_5: true).Format);
        Assert.Equal(GMImage.ImageFormat.Dds, GMImage.FromDds(dds.GetData()).Format);
        Assert.Equal(GMImage.ImageFormat.Unknown, ReadStoredImage("unknown!"u8.ToArray()).Format);
    }

    private static GMImage ReadStoredImage(byte[] data, bool gm2022_5 = false)
    {
        using MemoryStream stream = new(data);
        using FileBinaryReader reader = new(stream);
        return GMImage.FromBinaryReader(reader, stream.Length, gm2022_5);
    }

    private static void SetPixel(Span<byte> pixels, int index, byte blue, byte green, byte red, byte alpha)
    {
        var offset = index * 4;
        pixels[offset] = blue;
        pixels[offset + 1] = green;
        pixels[offset + 2] = red;
        pixels[offset + 3] = alpha;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void QoiRoundTripOfNoisyImagesWithLongRunsMatchesTheSource(int seed)
    {
        Random random = new(seed);
        GMImage image = new(257, 129);
        var pixels = image.GetRawImageData();
        for (var i = 0; i < pixels.Length; i += 4)
        {
            // Mix long runs, small steps, large jumps, alpha changes and a run that reaches the last pixel
            var mode = i > pixels.Length - 4000 ? 0 : random.Next(6);
            if (mode == 0 || i == 0)
            {
                pixels.Slice(i, 4).Fill(i == 0 ? (byte)0 : pixels[i - 4]);
                continue;
            }
            for (var c = 0; c < 4; c++)
            {
                pixels[i + c] = mode switch
                {
                    1 => (byte)(pixels[i - 4 + c] + random.Next(-1, 2)),
                    2 => (byte)(pixels[i - 4 + c] + random.Next(-15, 16)),
                    3 => c == 3 ? pixels[i - 4 + c] : (byte)random.Next(256),
                    4 => pixels[random.Next(i / 4) * 4 + c],
                    _ => (byte)random.Next(256)
                };
            }
        }
        var expected = pixels.ToArray();

        var decoded = QoiConverter.GetImageFromSpan(QoiConverter.GetArrayFromImage(image));

        Assert.Equal(expected, decoded.GetRawImageData().ToArray());
    }
}
