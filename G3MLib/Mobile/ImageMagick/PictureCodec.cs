using System.Buffers.Binary;
using System.IO;
using SkiaSharp;

namespace ImageMagick;

/// <summary>Decodes and encodes raster pictures through SkiaSharp, raw pixel buffers, DDS and 32-bit BMP.</summary>
internal static class PictureCodec
{
    public static (int Width, int Height, MagickFormat Format) ReadHeader(ReadOnlySpan<byte> data, IMagickReadSettings<byte>? settings)
    {
        if (data.Length == 0)
            throw new MagickException("The picture data is empty.");

        var expected = settings?.Format ?? MagickFormat.Unknown;
        if (settings is not null && expected is MagickFormat.Rgba or MagickFormat.Bgra)
        {
            var (width, height) = RequireRawSize(settings, data.Length);
            return (width, height, expected);
        }

        if (expected == MagickFormat.Dds || (expected == MagickFormat.Unknown && DdsCodec.IsDds(data)))
        {
            var (width, height) = DdsCodec.ReadSize(data);
            return (width, height, MagickFormat.Dds);
        }

        unsafe
        {
            fixed (byte* ptr = data)
            {
                using var skData = SKData.Create((IntPtr)ptr, data.Length);
                using var codec = SKCodec.Create(skData);
                return ValidateCodec(codec, expected);
            }
        }
    }

    public static (int Width, int Height, MagickFormat Format) ReadHeaderFromFile(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        using var stream = File.OpenRead(fileName);

        Span<byte> probe = stackalloc byte[128];
        var read = stream.Read(probe);
        if (read == 0)
            throw new MagickException("The picture file is empty.");
        if (DdsCodec.IsDds(probe[..read]))
        {
            var (width, height) = DdsCodec.ReadSize(probe[..read]);
            return (width, height, MagickFormat.Dds);
        }

        stream.Position = 0;
        using var codec = SKCodec.Create(stream);
        return ValidateCodec(codec, MagickFormat.Unknown);
    }

    public static (int Width, int Height, byte[] Rgba, MagickFormat Format) Decode(ReadOnlySpan<byte> data, IMagickReadSettings<byte>? settings)
    {
        if (data.Length == 0)
            throw new MagickException("The picture data is empty.");

        var expected = settings?.Format ?? MagickFormat.Unknown;
        if (settings is not null && expected is MagickFormat.Rgba or MagickFormat.Bgra)
        {
            var (width, height) = RequireRawSize(settings, data.Length);
            var rgba = data[..(width * height * 4)].ToArray();
            if (expected == MagickFormat.Bgra)
                Swizzle.RedBlue(rgba);
            return (width, height, rgba, expected);
        }

        if (expected == MagickFormat.Dds || (expected == MagickFormat.Unknown && DdsCodec.IsDds(data)))
        {
            var (width, height, rgba) = DdsCodec.Decode(data);
            return (width, height, rgba, MagickFormat.Dds);
        }

        unsafe
        {
            fixed (byte* ptr = data)
            {
                using var skData = SKData.Create((IntPtr)ptr, data.Length);
                using var codec = SKCodec.Create(skData)
                    ?? throw new MagickException("The data could not be read as a picture.");
                var (width, height, detected) = ValidateCodec(codec, expected);
                var rgba = DecodeFrame(codec, width, height, frameIndex: 0, priorFrame: -1, previous: null);
                return (width, height, rgba, detected);
            }
        }
    }

    public static List<MagickImage> DecodeFrames(ReadOnlySpan<byte> data, IMagickReadSettings<byte>? settings)
    {
        if (data.Length == 0)
            throw new MagickException("The picture data is empty.");

        var expected = settings?.Format ?? MagickFormat.Unknown;
        if (expected is MagickFormat.Rgba or MagickFormat.Bgra or MagickFormat.Dds
            || (expected == MagickFormat.Unknown && DdsCodec.IsDds(data)))
        {
            var (width, height, rgba, detected) = Decode(data, settings);
            return [new MagickImage(width, height, rgba, detected)];
        }

        unsafe
        {
            fixed (byte* ptr = data)
            {
                using var skData = SKData.Create((IntPtr)ptr, data.Length);
                using var codec = SKCodec.Create(skData)
                    ?? throw new MagickException("The data could not be read as a picture.");
                var (width, height, detected) = ValidateCodec(codec, expected);

                var count = Math.Max(1, codec.FrameCount);
                if ((long)width * height * 4 * count > Math.Max(1L << 28, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2))
                    throw new MagickException("The animation is too large to open.");
                var frameInfos = codec.FrameInfo;
                var frames = new List<MagickImage>(count);
                for (var i = 0; i < count; i++)
                {
                    byte[]? previous = null;
                    var prior = -1;
                    if (i < frameInfos.Length)
                    {
                        var required = frameInfos[i].RequiredFrame;
                        if (required >= 0 && required < frames.Count)
                        {
                            previous = frames[required].Rgba;
                            prior = required;
                        }
                    }

                    var rgba = DecodeFrame(codec, width, height, i, prior, previous);
                    var frame = new MagickImage(width, height, rgba, detected);
                    if (i < frameInfos.Length && frameInfos[i].Duration > 0)
                        frame.AnimationDelay = (uint)((frameInfos[i].Duration + 5) / 10);
                    frames.Add(frame);
                }

                if (detected == MagickFormat.Gif)
                {
                    // The codec counts the repeats after the first run, -1 for endless, and knows them once every frame is read
                    var runs = count == 1 ? 1 : (uint)(codec.RepetitionCount + 1);
                    foreach (var frame in frames)
                    {
                        frame.AnimationIterations = runs;
                        // Every frame is decoded whole, so the one before has to go
                        frame.GifDisposeMethod = GifDisposeMethod.Background;
                    }
                }

                return frames;
            }
        }
    }

    public static byte[] Encode(int width, int height, byte[] rgba, MagickFormat format)
    {
        if (width <= 0 || height <= 0 || rgba.Length != width * height * 4)
            throw new MagickException("The picture has no pixels to write.");

        switch (format)
        {
            case MagickFormat.Rgba:
                return (byte[])rgba.Clone();

            case MagickFormat.Bgra:
                var bgra = (byte[])rgba.Clone();
                Swizzle.RedBlue(bgra);
                return bgra;

            case MagickFormat.Dds:
                return DdsCodec.Encode(width, height, rgba);

            case MagickFormat.Png:
            case MagickFormat.Png32:
            case MagickFormat.Unknown:
                return EncodeWithSkia(width, height, rgba, SKEncodedImageFormat.Png, 100);

            case MagickFormat.Jpeg:
                return EncodeWithSkia(width, height, rgba, SKEncodedImageFormat.Jpeg, 92);

            case MagickFormat.WebP:
                return EncodeWithSkia(width, height, rgba, SKEncodedImageFormat.Webp, 90);

            case MagickFormat.Bmp:
                return EncodeBmp(width, height, rgba);

            default:
                throw new NotSupportedException($"Writing {format} pictures is not available on Android.");
        }
    }

    private static unsafe byte[] DecodeFrame(SKCodec codec, int width, int height, int frameIndex, int priorFrame, byte[]? previous)
    {
        var rgba = new byte[width * height * 4];
        if (previous is not null)
            Buffer.BlockCopy(previous, 0, rgba, 0, rgba.Length);

        // The codec's own alpha type only tells about the first frame
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        fixed (byte* dst = rgba)
        {
            var result = priorFrame >= 0 || frameIndex > 0
                ? codec.GetPixels(info, (IntPtr)dst, new SKCodecOptions(frameIndex, priorFrame))
                : codec.GetPixels(info, (IntPtr)dst);
            // As on desktop, a JPEG that is cut short gives the part that is there
            if (result != SKCodecResult.Success && (result != SKCodecResult.IncompleteInput || codec.EncodedFormat != SKEncodedImageFormat.Jpeg))
                throw new MagickException($"The picture could not be decoded ({result}).");
        }

        return rgba;
    }

    private static unsafe byte[] EncodeWithSkia(int width, int height, byte[] rgba, SKEncodedImageFormat format, int quality)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        fixed (byte* ptr = rgba)
        {
            using var pixmap = new SKPixmap(info, (IntPtr)ptr, width * 4);
            using var encoded = pixmap.Encode(format, quality);
            if (encoded is null)
                throw new MagickException($"The picture could not be encoded as {format}.");
            return encoded.ToArray();
        }
    }

    // 32-bit uncompressed BGRA BMP (bottom-up rows), so BMP output works without a Skia encoder. The version 5 header names the alpha channel.
    private static byte[] EncodeBmp(int width, int height, byte[] rgba)
    {
        const int headerSize = 138;
        var pixelBytes = (long)width * height * 4;
        if (headerSize + pixelBytes > Array.MaxLength)
            throw new MagickException("The picture is too large for a BMP file.");

        var output = new byte[headerSize + pixelBytes];
        Span<byte> header = output;
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(header[2..], output.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[10..], headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[14..], 124);
        BinaryPrimitives.WriteInt32LittleEndian(header[18..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[22..], height);
        BinaryPrimitives.WriteInt16LittleEndian(header[26..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[28..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(header[30..], 3); // the channel masks follow
        BinaryPrimitives.WriteInt32LittleEndian(header[34..], (int)pixelBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(header[54..], 0x00FF0000);
        BinaryPrimitives.WriteUInt32LittleEndian(header[58..], 0x0000FF00);
        BinaryPrimitives.WriteUInt32LittleEndian(header[62..], 0x000000FF);
        BinaryPrimitives.WriteUInt32LittleEndian(header[66..], 0xFF000000);
        BinaryPrimitives.WriteUInt32LittleEndian(header[70..], 0x73524742); // sRGB

        var stride = width * 4;
        for (var y = 0; y < height; y++)
        {
            var srcRow = (height - 1 - y) * stride;
            var dstRow = headerSize + y * stride;
            for (var x = 0; x < stride; x += 4)
            {
                output[dstRow + x] = rgba[srcRow + x + 2];
                output[dstRow + x + 1] = rgba[srcRow + x + 1];
                output[dstRow + x + 2] = rgba[srcRow + x];
                output[dstRow + x + 3] = rgba[srcRow + x + 3];
            }
        }

        return output;
    }

    private static (int Width, int Height, MagickFormat Format) ValidateCodec(SKCodec? codec, MagickFormat expected)
    {
        if (codec is null)
            throw new MagickException("The data could not be read as a picture.");

        var width = codec.Info.Width;
        var height = codec.Info.Height;
        if (width <= 0 || height <= 0 || (long)width * height * 4 > Array.MaxLength)
            throw new MagickException("The picture has no usable size.");

        var detected = FromSkia(codec.EncodedFormat);
        if (!MatchesFormat(expected, detected))
            throw new MagickException($"The picture is {detected}, not {expected}.");

        return (width, height, detected);
    }

    private static (int Width, int Height) RequireRawSize(IMagickReadSettings<byte> settings, int length)
    {
        if (settings.Width is not > 0 || settings.Height is not > 0)
            throw new MagickException("Raw pixel data needs both width and height.");
        var byteCount = (long)settings.Width.Value * settings.Height.Value * 4;
        if (byteCount > Array.MaxLength)
            throw new MagickException("The picture size is too large.");
        if (length < byteCount)
            throw new MagickException("The raw pixel data is shorter than the stated size.");
        return ((int)settings.Width.Value, (int)settings.Height.Value);
    }

    private static MagickFormat FromSkia(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Png => MagickFormat.Png,
        SKEncodedImageFormat.Jpeg => MagickFormat.Jpeg,
        SKEncodedImageFormat.Bmp => MagickFormat.Bmp,
        SKEncodedImageFormat.Gif => MagickFormat.Gif,
        SKEncodedImageFormat.Webp => MagickFormat.WebP,
        _ => MagickFormat.Unknown,
    };

    private static bool MatchesFormat(MagickFormat expected, MagickFormat actual) => expected switch
    {
        MagickFormat.Unknown => true,
        MagickFormat.Png or MagickFormat.Png32 => actual is MagickFormat.Png or MagickFormat.Png32,
        _ => expected == actual,
    };
}
