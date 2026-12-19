using System.IO;

namespace ImageMagick;

public partial class MagickImage
{
    public void ReadPixels(byte[] data, IPixelReadSettings<byte> settings)
    {
        ArgumentNullException.ThrowIfNull(data);
        ReadPixels(data.AsSpan(), settings);
    }

    public void ReadPixels(ReadOnlySpan<byte> data, IPixelReadSettings<byte> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.StorageType != StorageType.Char)
            throw new NotSupportedException($"Pixel storage type '{settings.StorageType}' is not available on Android.");

        var read = settings.ReadSettings;
        if (read.Width is not > 0 || read.Height is not > 0)
            throw new MagickException("Pixel read settings need both width and height.");

        var bgra = settings.Mapping?.ToUpperInvariant() switch
        {
            "RGBA" => false,
            "BGRA" => true,
            _ => throw new NotSupportedException($"Pixel mapping '{settings.Mapping}' is not available on Android."),
        };

        var (width, height) = ValidateSize(read.Width.Value, read.Height.Value);
        var expectedBytes = width * height * 4;
        if (data.Length < expectedBytes)
            throw new MagickException("The pixel buffer is shorter than the stated size.");

        var pixels = data[..expectedBytes].ToArray();
        if (bgra)
            Swizzle.RedBlue(pixels);

        Columns = width;
        Rows = height;
        _rgba = pixels;
        // Real Magick.NET leaves ReadPixels in MIFF rather than raw RGBA/BGRA; Unknown makes a default write emit PNG instead of raw bytes.
        Format = MagickFormat.Unknown;
    }
    private void ApplyReadSettings(IMagickReadSettings<byte>? readSettings)
    {
        if (readSettings is null)
            return;
        _settings.ColorSpace = readSettings.ColorSpace;
        _settings.Compression = readSettings.Compression;
        if (readSettings.Depth != 0)
            _settings.Depth = readSettings.Depth;
    }
}
