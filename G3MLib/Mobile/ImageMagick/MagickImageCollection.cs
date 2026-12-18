using System.Collections;
using System.IO;

namespace ImageMagick;

/// <summary>An ordered list of pictures, such as the frames of an animated GIF.</summary>
public interface IMagickImageCollection<TQuantumType> : IList<IMagickImage<TQuantumType>>, IDisposable
{
    void Coalesce();

    void Write(Stream stream, MagickFormat format);
}

/// <summary>Holds the frames of a multi-frame picture; decodes animated GIFs through SkiaSharp.</summary>
public class MagickImageCollection : IMagickImageCollection<byte>
{
    private readonly List<IMagickImage<byte>> _images = [];

    public MagickImageCollection()
    {
    }

    public MagickImageCollection(byte[] data)
        : this(data, null)
    {
    }

    public MagickImageCollection(byte[] data, IMagickReadSettings<byte>? readSettings)
    {
        ArgumentNullException.ThrowIfNull(data);
        foreach (var frame in PictureCodec.DecodeFrames(data, readSettings))
            _images.Add(frame);
    }

    public IMagickImage<byte> this[int index]
    {
        get => _images[index];
        set => _images[index] = value;
    }

    public int Count => _images.Count;

    public bool IsReadOnly => false;

    public void Add(IMagickImage<byte> item) => _images.Add(item);

    public void Clear() => _images.Clear();

    // Frames decoded from an animated GIF are already composited onto their prior frames by SKCodec.
    public void Coalesce()
    {
    }

    public bool Contains(IMagickImage<byte> item) => _images.Contains(item);

    public void CopyTo(IMagickImage<byte>[] array, int arrayIndex) => _images.CopyTo(array, arrayIndex);

    public void Dispose()
    {
        foreach (var image in _images)
            image.Dispose();
        _images.Clear();
        GC.SuppressFinalize(this);
    }

    public IEnumerator<IMagickImage<byte>> GetEnumerator() => _images.GetEnumerator();

    public int IndexOf(IMagickImage<byte> item) => _images.IndexOf(item);

    public void Insert(int index, IMagickImage<byte> item) => _images.Insert(index, item);

    public bool Remove(IMagickImage<byte> item) => _images.Remove(item);

    public void RemoveAt(int index) => _images.RemoveAt(index);

    public void Write(Stream stream, MagickFormat format)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (format == MagickFormat.Gif)
            throw new NotSupportedException("Writing GIF pictures is not available on Android.");
        if (_images.Count == 1)
        {
            _images[0].Write(stream, format);
            return;
        }

        throw new NotSupportedException($"Writing multi-frame {format} pictures is not available on Android.");
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
