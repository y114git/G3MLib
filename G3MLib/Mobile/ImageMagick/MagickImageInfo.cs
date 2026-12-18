namespace ImageMagick;

/// <summary>The size and format of a picture, read from its header without decoding its pixels.</summary>
public interface IMagickImageInfo
{
    MagickFormat Format { get; }

    uint Height { get; }

    uint Width { get; }
}

/// <summary>Reads the size and format of a picture file or byte array from its header.</summary>
public class MagickImageInfo : IMagickImageInfo
{
    public MagickImageInfo(string fileName)
    {
        var (width, height, format) = PictureCodec.ReadHeaderFromFile(fileName);
        Width = (uint)width;
        Height = (uint)height;
        Format = format;
    }

    public MagickImageInfo(byte[] data)
        : this(data, null)
    {
    }

    public MagickImageInfo(byte[] data, IMagickReadSettings<byte>? readSettings)
    {
        ArgumentNullException.ThrowIfNull(data);
        var (width, height, format) = PictureCodec.ReadHeader(data, readSettings);
        Width = (uint)width;
        Height = (uint)height;
        Format = format;
    }

    public MagickFormat Format { get; }

    public uint Height { get; }

    public uint Width { get; }
}
