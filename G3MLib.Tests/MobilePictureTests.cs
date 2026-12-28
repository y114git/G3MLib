#if MOBILE
using ImageMagick;

namespace G3MLib.Tests;

public sealed class MobilePictureTests
{
    [Fact]
    public void ColorsWithTheSameValuesAreEqual()
    {
        Assert.Equal(new MagickColor(255, 0, 0, 255), MagickColors.Red);
        Assert.True(MagickColors.Red == new MagickColor(255, 0, 0, 255));
        Assert.True(MagickColors.Red != MagickColors.Blue);
    }

    [Theory]
    [InlineData(255, 0, 0, 255, 255, 0, 0, 255)]
    [InlineData(255, 0, 0, 0, 0, 0, 255, 255)]
    [InlineData(255, 0, 0, 128, 128, 0, 127, 255)]
    public void OverBlendsByAlpha(byte r, byte g, byte b, byte a, byte er, byte eg, byte eb, byte ea)
    {
        using MagickImage target = new(MagickColors.Blue, 2, 2);
        using MagickImage source = new(new MagickColor(r, g, b, a), 1, 1);

        target.Composite(source, 1, 1, CompositeOperator.Over);

        Assert.Equal(new MagickColor(er, eg, eb, ea), target.GetPixels().GetPixel(1, 1).ToColor());
        Assert.Equal(MagickColors.Blue, target.GetPixels().GetPixel(0, 0).ToColor());
    }

    // The expected values below are what Magick.NET gives on desktop.
    [Theory]
    [InlineData(20, 10, 16, 16, 16, 8)]
    [InlineData(33, 17, 66, 35, 66, 34)]
    [InlineData(50, 25, 101, 51, 101, 51)]
    [InlineData(61, 37, 200, 0, 200, 121)]
    public void ResizingIntoABoxKeepsProportions(uint width, uint height, uint boxWidth, uint boxHeight, uint newWidth, uint newHeight)
    {
        using MagickImage bilinear = new(MagickColors.Red, width, height);
        using MagickImage filtered = new(MagickColors.Red, width, height);

        bilinear.InterpolativeResize(boxWidth, boxHeight, PixelInterpolateMethod.Bilinear);
        filtered.Resize(new MagickGeometry(boxWidth, boxHeight));

        Assert.Equal((newWidth, newHeight), (bilinear.Width, bilinear.Height));
        Assert.Equal((newWidth, newHeight), (filtered.Width, filtered.Height));
    }

    [Theory]
    [InlineData(CompositeOperator.Copy, 255, 0, 0, 100)]
    [InlineData(CompositeOperator.Over, 115, 0, 140, 222)]
    public void ExtentDrawsThePictureWithItsComposeOperator(CompositeOperator compose, byte r, byte g, byte b, byte a)
    {
        using MagickImage image = new(new MagickColor(255, 0, 0, 100), 3, 3) { Compose = compose };

        image.Extent(new MagickGeometry(-1, -1, 4, 4), new MagickColor(0, 0, 255, 200));

        Assert.Equal(new MagickColor(r, g, b, a), image.GetPixels().GetPixel(1, 1).ToColor());
        Assert.Equal(new MagickColor(0, 0, 255, 200), image.GetPixels().GetPixel(0, 0).ToColor());
    }

    [Fact]
    public void PicturesComposeOverByDefault()
    {
        using MagickImage image = new(MagickColors.Red, 1, 1);
        Assert.Equal(CompositeOperator.Over, image.Compose);
    }

    [Fact]
    public void BmpKeepsTransparency()
    {
        MagickColor half = new(200, 100, 50, 128);
        using MagickImage image = new(half, 3, 2);

        using MagickImage read = new(image.ToByteArray(MagickFormat.Bmp));

        Assert.Equal(half, read.GetPixels().GetPixel(2, 1).ToColor());
    }

    [Fact]
    public void ResizeGivesTheSamePixelsAsOnDesktop()
    {
        byte[] pixels = [255, 0, 0, 255, 0, 255, 0, 128, 0, 0, 255, 0, 255, 255, 255, 64];
        using MagickImage image = new(pixels, new PixelReadSettings(2, 2, StorageType.Char, PixelMapping.RGBA));

        image.Resize(new MagickGeometry(4, 3) { IgnoreAspectRatio = true });

        Assert.Equal([255, 0, 0, 255, 219, 36, 0, 226, 101, 154, 0, 160, 0, 255, 0, 124, 255, 0, 0, 127, 221, 51, 17, 120, 137, 177, 59, 103, 89, 255, 89, 95, 255, 0, 0, 0, 255, 255, 255, 14, 255, 255, 255, 47, 255, 255, 255, 66], image.GetPixels().ToByteArray(PixelMapping.RGBA));
    }

    // What the import scripts do to a sprite frame before it is packed
    [Fact]
    public void TrimLeavesThePartThatIsDrawn()
    {
        using MagickImage image = new(MagickColors.Transparent, 5, 4);
        using MagickImage dot = new(MagickColors.Blue, 2, 1);
        image.Composite(dot, 0, 3, CompositeOperator.Over);

        image.BorderColor = MagickColors.Transparent;
        image.Border(1);
        var box = image.BoundingBox;
        image.Trim();

        Assert.Equal((1, 4, 2u, 1u), (box.X, box.Y, box.Width, box.Height));
        Assert.Equal((2u, 1u), (image.Width, image.Height));
        Assert.Equal(MagickColors.Blue, image.GetPixels().GetPixel(1, 0).ToColor());
    }

    [Fact]
    public void AnEmptyPictureHasNoBoundingBox()
    {
        using MagickImage image = new(MagickColors.Transparent, 5, 4);
        Assert.Null(image.BoundingBox);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(255)]
    [InlineData(3000)]
    public void GifKeepsFramesDelaysAndColors(int colors)
    {
        const int width = 90;
        const int height = 70;
        using MagickImageCollection written = new();
        for (var frame = 0; frame < 3; frame++)
        {
            var pixels = new byte[width * height * 4];
            for (var i = 0; i < width * height; i++)
            {
                var color = i * (frame + 7) % colors * 5003;
                pixels[i * 4] = (byte)color;
                pixels[i * 4 + 1] = (byte)(color >> 8);
                pixels[i * 4 + 2] = (byte)(color >> 16);
                pixels[i * 4 + 3] = (byte)(i % 11 == 0 ? 0 : 255);
            }

            written.Add(new MagickImage(pixels, new PixelReadSettings(width, height, StorageType.Char, PixelMapping.RGBA)) { AnimationDelay = 7, GifDisposeMethod = GifDisposeMethod.Background });
        }

        using MemoryStream stream = new();
        written.Write(stream, MagickFormat.Gif);
        using MagickImageCollection read = new(stream.ToArray());

        Assert.Equal(3, read.Count);
        for (var frame = 0; frame < 3; frame++)
        {
            Assert.Equal(7u, read[frame].AnimationDelay);
            var expected = written[frame].GetPixels().ToByteArray(PixelMapping.RGBA);
            var actual = read[frame].GetPixels().ToByteArray(PixelMapping.RGBA);
            for (var i = 0; i < expected.Length; i += 4)
            {
                Assert.Equal(expected[i + 3], actual[i + 3]);
                for (var c = i; expected[i + 3] != 0 && c < i + 3; c++)
                    Assert.InRange(actual[c], expected[c] - (colors <= 255 ? 0 : 48), expected[c] + (colors <= 255 ? 0 : 48));
            }
        }
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(3u)]
    public void AGifReadAndWrittenAgainPlaysTheSame(uint runs)
    {
        using MagickImageCollection written = [];
        for (var frame = 0; frame < 3; frame++)
        {
            var pixels = new byte[3 * 4];
            pixels[frame * 4] = pixels[frame * 4 + 3] = 255;
            written.Add(new MagickImage(pixels, new PixelReadSettings(3, 1, StorageType.Char, PixelMapping.RGBA)) { AnimationIterations = runs, GifDisposeMethod = GifDisposeMethod.Background });
        }

        using var once = Copy(written);
        using var twice = Copy(once);

        for (var frame = 0; frame < 3; frame++)
        {
            Assert.Equal(runs, twice[frame].AnimationIterations);
            Assert.Equal(written[frame].GetPixels().ToByteArray(PixelMapping.RGBA), twice[frame].GetPixels().ToByteArray(PixelMapping.RGBA));
        }

        static MagickImageCollection Copy(MagickImageCollection frames)
        {
            using MemoryStream stream = new();
            frames.Write(stream, MagickFormat.Gif);
            return new MagickImageCollection(stream.ToArray());
        }
    }

    // The size of the box is what ImageMagick gives, odd as it is.
    [Theory]
    [InlineData(true, 3, 0, 2u, 3u)]
    [InlineData(false, 0, 2, 5u, 1u)]
    public void TwoFlatHalvesTrimAsOnDesktop(bool sideBySide, int x, int y, uint width, uint height)
    {
        var pixels = new byte[6 * 4 * 4];
        for (var i = 0; i < 6 * 4; i++)
        {
            pixels[i * 4] = (sideBySide ? i % 6 < 3 : i / 6 < 2) ? (byte)255 : (byte)0;
            pixels[i * 4 + 3] = 255;
        }

        using MagickImage image = new(pixels, new PixelReadSettings(6, 4, StorageType.Char, PixelMapping.RGBA));
        var box = image.BoundingBox;
        Assert.NotNull(box);
        Assert.Equal((x, y, width, height), (box.X, box.Y, box.Width, box.Height));
        image.Trim();
        Assert.Equal((width, height), (image.Width, image.Height));
    }

    [Fact]
    public void AGifWhoseFirstFrameHasNoClearPixelOpens()
    {
        using MagickImageCollection written = [new MagickImage(MagickColors.Red, 2, 1), new MagickImage([0, 0, 255, 255, 0, 0, 0, 0], new PixelReadSettings(2, 1, StorageType.Char, PixelMapping.RGBA))];
        foreach (var frame in written)
            frame.GifDisposeMethod = GifDisposeMethod.Background;
        using MemoryStream stream = new();
        written.Write(stream, MagickFormat.Gif);

        using MagickImageCollection read = new(stream.ToArray());

        Assert.Equal(written[1].GetPixels().ToByteArray(PixelMapping.RGBA), read[1].GetPixels().ToByteArray(PixelMapping.RGBA));
    }

    // Desktop reads a JPEG without its end and refuses the other formats.
    [Theory]
    [InlineData(MagickFormat.Jpeg, true)]
    [InlineData(MagickFormat.Bmp, false)]
    public void OnlyAJpegOpensWithoutItsEnd(MagickFormat format, bool opens)
    {
        using MagickImage image = new(MagickColors.Red, 16, 16);
        var data = image.ToByteArray(format)[..^4];

        var error = Record.Exception(() => new MagickImage(data).Dispose());

        Assert.Equal(opens, error is null);
    }

    [Fact]
    public void AWrongSizeInASmallFileTakesNoMemory()
    {
        using MagickImage small = new(MagickColors.Red, 4, 4);
        var dds = small.ToByteArray(MagickFormat.Dds);
        BitConverter.TryWriteBytes(dds.AsSpan(12), 23000);
        BitConverter.TryWriteBytes(dds.AsSpan(16), 23000);
        using MagickImageCollection frames = [.. Enumerable.Range(0, 200).Select(_ => new MagickImage(MagickColors.Red, 1, 1))];
        using MemoryStream stream = new();
        frames.Write(stream, MagickFormat.Gif);
        var gif = stream.ToArray();
        BitConverter.TryWriteBytes(gif.AsSpan(6), (ushort)20000);
        BitConverter.TryWriteBytes(gif.AsSpan(8), (ushort)20000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<MagickException>(() => new MagickImage(dds));
        Assert.Throws<MagickException>(() => new MagickImageCollection(gif));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1 << 20);
    }

    [Fact]
    public void WhatCannotBeDoneIsRefused()
    {
        MagickImage image = new(MagickColors.Red, 1, 1);
        Assert.Throws<NotSupportedException>(() => image.Write("picture.tga"));
        Assert.Throws<MagickException>(() => image.Resize(new MagickGeometry(uint.MaxValue, uint.MaxValue)));
        image.Dispose();
        Assert.Throws<MagickException>(() => image.Resize(new MagickGeometry(8, 8) { IgnoreAspectRatio = true }));
    }

    [Fact]
    public void ScriptsReachTheSameLibrariesAsOnDesktop()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".csx");
        File.WriteAllText(path, """
            using System.Collections.ObjectModel;
            using System.IO.Compression;
            using System.Text.Encodings.Web;
            using ImageMagick.Drawing;
            var encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            var list = new ObservableCollection<ZipArchive>();
            """);
        try
        {
            Assert.NotNull(G3MLib.DataFile.Scripting.ScriptRunner.Compile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
#endif
