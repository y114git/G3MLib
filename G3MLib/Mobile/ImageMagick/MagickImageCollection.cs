using System.Collections;
using System.IO;

namespace ImageMagick;

/// <summary>An ordered list of pictures, such as the frames of an animated GIF.</summary>
public interface IMagickImageCollection<TQuantumType> : IList<IMagickImage<TQuantumType>>, IDisposable
{
    void Coalesce();

    void Optimize();

    void Write(string fileName);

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

    public MagickImageCollection(string fileName)
        : this(fileName, null)
    {
    }

    public MagickImageCollection(string fileName, IMagickReadSettings<byte>? readSettings)
        : this(File.ReadAllBytes(fileName), readSettings)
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

    // Only makes a GIF smaller; every frame is written whole here.
    public void Optimize()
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

    /// <summary>Writes the pictures in the format of the file's extension.</summary>
    public void Write(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        using var stream = new MemoryStream();
        Write(stream, MagickImage.FormatOf(fileName) ?? _images.FirstOrDefault()?.Format ?? MagickFormat.Unknown);
        File.WriteAllBytes(fileName, stream.ToArray());
    }

    public void Write(Stream stream, MagickFormat format)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (_images.Count == 0)
            throw new MagickException("There are no pictures to write.");
        if (format == MagickFormat.Gif)
        {
            stream.Write(GifEncoder.Encode([.. _images.Cast<MagickImage>().Select(image => (image.Columns, image.Rows, image.Rgba, (IMagickImage<byte>)image))]));
            return;
        }

        if (_images.Count == 1)
        {
            _images[0].Write(stream, format);
            return;
        }

        throw new NotSupportedException($"Writing multi-frame {format} pictures is not available on Android.");
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
