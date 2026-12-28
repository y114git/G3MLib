using System.IO;

namespace ImageMagick;

/// <summary>A picture whose pixels are held as four 8-bit straight-alpha channels.</summary>
public interface IMagickImage<TQuantumType> : IDisposable
{
    uint AnimationDelay { get; set; }

    uint AnimationIterations { get; set; }

    IMagickColor<TQuantumType>? BackgroundColor { get; set; }

    IMagickColor<TQuantumType>? BorderColor { get; set; }

    IMagickGeometry? BoundingBox { get; }

    CompositeOperator Compose { get; set; }

    uint Depth { get; set; }

    MagickFormat Format { get; set; }

    GifDisposeMethod GifDisposeMethod { get; set; }

    uint Height { get; }

    IMagickSettings<TQuantumType> Settings { get; }

    uint Width { get; }

    void Alpha(AlphaOption value);

    void Border(uint size);

    IMagickImage<TQuantumType> Clone();

    IMagickImage<TQuantumType> CloneArea(int x, int y, uint width, uint height);

    void Composite(IMagickImage<TQuantumType> image, int x, int y, CompositeOperator compose);

    void Crop(IMagickGeometry geometry);

    void Crop(uint width, uint height);

    void Extent(IMagickGeometry geometry, IMagickColor<TQuantumType> backgroundColor);

    IPixelCollection<TQuantumType> GetPixels();

    IUnsafePixelCollection<TQuantumType> GetPixelsUnsafe();

    void InterpolativeResize(uint width, uint height, PixelInterpolateMethod method);

    void ReadPixels(byte[] data, IPixelReadSettings<TQuantumType> settings);

    void ReadPixels(ReadOnlySpan<byte> data, IPixelReadSettings<TQuantumType> settings);

    void ResetPage();

    void Resize(IMagickGeometry geometry);

    void SetBitDepth(uint value);

    void SetCompression(CompressionMethod value);

    void Strip();

    void Trim();

    byte[] ToByteArray();

    byte[] ToByteArray(MagickFormat format);

    void Write(string fileName);

    void Write(string fileName, MagickFormat format);

    void Write(Stream stream);

    void Write(Stream stream, MagickFormat format);
}
