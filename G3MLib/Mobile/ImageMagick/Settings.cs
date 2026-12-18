namespace ImageMagick;

public interface IMagickSettings<TQuantumType>
{
    ColorSpace ColorSpace { get; set; }

    CompressionMethod Compression { get; set; }

    uint Depth { get; set; }

    MagickFormat Format { get; set; }

    void SetDefine(MagickFormat format, string name, int value);

    void SetDefine(MagickFormat format, string name, string value);
}

public interface IMagickReadSettings<TQuantumType> : IMagickSettings<TQuantumType>
{
    uint? Height { get; set; }

    uint? Width { get; set; }
}

/// <summary>The settings of a picture: its format, color space and bit depth.</summary>
public class MagickSettings : IMagickSettings<byte>
{
    public ColorSpace ColorSpace { get; set; }

    public CompressionMethod Compression { get; set; }

    public uint Depth { get; set; } = 8;

    public MagickFormat Format { get; set; }

    // Skia's encoders have no options for a PNG's compression or chunks, so a define is accepted and has no effect.
    public void SetDefine(MagickFormat format, string name, int value)
    {
    }

    public void SetDefine(MagickFormat format, string name, string value)
    {
    }
}

public class MagickReadSettings : MagickSettings, IMagickReadSettings<byte>
{
    public uint? Height { get; set; }

    public uint? Width { get; set; }
}

/// <summary>How a block of raw pixels is laid out.</summary>
public interface IPixelReadSettings<TQuantumType>
{
    string Mapping { get; set; }

    IMagickReadSettings<TQuantumType> ReadSettings { get; }

    StorageType StorageType { get; set; }
}

/// <summary>The size, value type and channel order of a block of raw pixels.</summary>
public class PixelReadSettings : IPixelReadSettings<byte>
{
    public PixelReadSettings(uint width, uint height, StorageType storageType, PixelMapping mapping)
    {
        ReadSettings = new MagickReadSettings { Width = width, Height = height };
        StorageType = storageType;
        Mapping = mapping.ToString();
    }

    public string Mapping { get; set; }

    public IMagickReadSettings<byte> ReadSettings { get; }

    public StorageType StorageType { get; set; }
}
