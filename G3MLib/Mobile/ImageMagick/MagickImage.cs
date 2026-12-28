using System.IO;

namespace ImageMagick;

/// <summary>A managed 8-bit straight-alpha RGBA picture that stands in for Magick.NET on Android.</summary>
public partial class MagickImage : IMagickImage<byte>
{
    private readonly MagickSettings _settings = new();
    private byte[] _rgba = [];

    public MagickImage()
    {
    }

    public MagickImage(IMagickImage<byte> image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image is MagickImage other)
        {
            Columns = other.Columns;
            Rows = other.Rows;
            _rgba = (byte[])other._rgba.Clone();
        }
        else
        {
            Columns = checked((int)image.Width);
            Rows = checked((int)image.Height);
            using var pixels = image.GetPixels();
            _rgba = pixels.ToByteArray(PixelMapping.RGBA) ?? new byte[Columns * Rows * 4];
        }

        CopyMetadataFrom(image);
    }

    public MagickImage(IMagickColor<byte> color, uint width, uint height)
    {
        ArgumentNullException.ThrowIfNull(color);
        var (w, h) = ValidateSize(width, height);
        Columns = w;
        Rows = h;
        _rgba = new byte[w * h * 4];
        Fill(_rgba, color);
    }

    public MagickImage(byte[] data)
        : this(data, (IMagickReadSettings<byte>?)null)
    {
    }

    public MagickImage(byte[] data, IMagickReadSettings<byte>? readSettings)
    {
        ArgumentNullException.ThrowIfNull(data);
        var (width, height, rgba, format) = PictureCodec.Decode(data, readSettings);
        Columns = width;
        Rows = height;
        _rgba = rgba;
        Format = format;
        ApplyReadSettings(readSettings);
    }

    public MagickImage(ReadOnlySpan<byte> data, IPixelReadSettings<byte> settings)
    {
        ReadPixels(data, settings);
    }

    public MagickImage(string fileName)
        : this(fileName, null)
    {
    }

    public MagickImage(string fileName, IMagickReadSettings<byte>? readSettings)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var bytes = File.ReadAllBytes(fileName);
        var (width, height, rgba, format) = PictureCodec.Decode(bytes, readSettings);
        Columns = width;
        Rows = height;
        _rgba = rgba;
        Format = format;
        ApplyReadSettings(readSettings);
    }

    internal MagickImage(int width, int height, byte[] rgba, MagickFormat format)
    {
        Columns = width;
        Rows = height;
        _rgba = rgba;
        Format = format;
    }

    internal int Columns { get; private set; }

    internal int Rows { get; private set; }

    internal byte[] Rgba => _rgba;

    public uint AnimationDelay { get; set; }

    public uint AnimationIterations { get; set; }

    public IMagickColor<byte>? BackgroundColor { get; set; } = MagickColors.White;

    public IMagickColor<byte>? BorderColor { get; set; } = new MagickColor(223, 223, 223, 255);

    public CompositeOperator Compose { get; set; } = CompositeOperator.Over;

    public uint Depth
    {
        get => _settings.Depth;
        set => _settings.Depth = value;
    }

    public MagickFormat Format
    {
        get => _settings.Format;
        set => _settings.Format = value;
    }

    public GifDisposeMethod GifDisposeMethod { get; set; }

    public uint Height => (uint)Rows;

    public IMagickSettings<byte> Settings => _settings;

    public uint Width => (uint)Columns;
    public IMagickImage<byte> Clone() => new MagickImage(this);
    public IPixelCollection<byte> GetPixels() => new PixelCollection(this);

    public IUnsafePixelCollection<byte> GetPixelsUnsafe() => new PixelCollection(this);
    public void Dispose()
    {
        _rgba = [];
        Columns = 0;
        Rows = 0;
        GC.SuppressFinalize(this);
    }
    private void CopyMetadataFrom(IMagickImage<byte> source)
    {
        Format = source.Format;
        Depth = source.Depth;
        Compose = source.Compose;
        BackgroundColor = source.BackgroundColor;
        BorderColor = source.BorderColor;
        AnimationDelay = source.AnimationDelay;
        AnimationIterations = source.AnimationIterations;
        GifDisposeMethod = source.GifDisposeMethod;
        _settings.ColorSpace = source.Settings.ColorSpace;
        _settings.Compression = source.Settings.Compression;
    }
    private static (int Width, int Height) ValidateSize(uint width, uint height)
    {
        if (width == 0 || height == 0)
            throw new MagickException("A picture needs a non-zero width and height.");
        if ((ulong)width * height > (ulong)Array.MaxLength / 4)
            throw new MagickException("The picture size is too large.");
        return ((int)width, (int)height);
    }
}
