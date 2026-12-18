namespace ImageMagick;

/// <summary>One pixel of a picture.</summary>
public interface IPixel<TQuantumType>
{
    IMagickColor<TQuantumType> ToColor();
}

/// <summary>Read and write access to the pixels of a picture.</summary>
public interface IPixelCollection<TQuantumType> : IDisposable
{
    IPixel<TQuantumType> GetPixel(int x, int y);

    ReadOnlySpan<TQuantumType> GetReadOnlyArea(int x, int y, uint width, uint height);

    void SetPixel(int x, int y, ReadOnlySpan<TQuantumType> value);

    byte[]? ToByteArray(PixelMapping mapping);
}

/// <summary>Pixel access that Magick.NET also offers by pointer; here it is the same as <see cref="IPixelCollection{TQuantumType}"/>.</summary>
public interface IUnsafePixelCollection<TQuantumType> : IPixelCollection<TQuantumType>
{
}

internal sealed class Pixel(byte red, byte green, byte blue, byte alpha) : IPixel<byte>
{
    public IMagickColor<byte> ToColor() => new MagickColor(red, green, blue, alpha);
}

// A live view on the picture: a change made through it shows in the picture, as with Magick.NET.
internal sealed class PixelCollection(MagickImage image) : IUnsafePixelCollection<byte>
{
    public IPixel<byte> GetPixel(int x, int y)
    {
        var at = Offset(x, y);
        var rgba = image.Rgba;
        return new Pixel(rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]);
    }

    public ReadOnlySpan<byte> GetReadOnlyArea(int x, int y, uint width, uint height)
    {
        var columns = image.Columns;
        if (x < 0 || y < 0 || (long)x + width > columns || (long)y + height > image.Rows)
            throw new MagickException("The area is outside the picture.");
        if (x == 0 && width == columns)
            return image.Rgba.AsSpan(y * columns * 4, (int)height * columns * 4);

        var area = new byte[(int)width * (int)height * 4];
        for (var row = 0; row < height; row++)
            image.Rgba.AsSpan(Offset(x, y + row), (int)width * 4).CopyTo(area.AsSpan(row * (int)width * 4));
        return area;
    }

    public void SetPixel(int x, int y, ReadOnlySpan<byte> value)
    {
        if (value.Length != 4)
            throw new MagickException("A pixel needs four values: red, green, blue and alpha.");
        value.CopyTo(image.Rgba.AsSpan(Offset(x, y), 4));
    }

    public byte[]? ToByteArray(PixelMapping mapping)
    {
        var copy = (byte[])image.Rgba.Clone();
        if (mapping == PixelMapping.BGRA)
            Swizzle.RedBlue(copy);
        return copy;
    }

    public void Dispose()
    {
    }

    private int Offset(int x, int y)
    {
        if (x < 0 || y < 0 || x >= image.Columns || y >= image.Rows)
            throw new MagickException("The pixel is outside the picture.");
        return (y * image.Columns + x) * 4;
    }
}

internal static class Swizzle
{
    // RGBA to BGRA and back.
    public static void RedBlue(Span<byte> pixels)
    {
        for (var i = 0; i + 3 < pixels.Length; i += 4)
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
    }
}
