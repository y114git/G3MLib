using System.IO;

namespace ImageMagick;

public partial class MagickImage
{
    public byte[] ToByteArray() => ToByteArray(Format);

    public byte[] ToByteArray(MagickFormat format) => format == MagickFormat.Gif && Columns > 0
        ? GifEncoder.Encode([(Columns, Rows, _rgba, this)])
        : PictureCodec.Encode(Columns, Rows, _rgba, format);

    /// <summary>Writes the picture in the format of the file's extension, or in its own format when the extension names none.</summary>
    public void Write(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        Write(fileName, FormatOf(fileName) ?? Format);
    }

    internal static MagickFormat? FormatOf(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => MagickFormat.Png,
        ".jpg" or ".jpeg" => MagickFormat.Jpeg,
        ".bmp" => MagickFormat.Bmp,
        ".gif" => MagickFormat.Gif,
        ".webp" => MagickFormat.WebP,
        ".dds" => MagickFormat.Dds,
        // Desktop writes these; the picture's own format under such a name would be a broken file
        ".tga" or ".tif" or ".tiff" or ".ico" or ".psd" or ".jxl" or ".jp2" or ".avif" or ".heic" or ".pdf" or ".svg" =>
            throw new NotSupportedException($"Writing {Path.GetExtension(fileName)} files is not available on Android."),
        _ => null,
    };

    public void Write(string fileName, MagickFormat format) => File.WriteAllBytes(fileName, ToByteArray(format));

    public void Write(Stream stream) => Write(stream, Format);

    public void Write(Stream stream, MagickFormat format)
    {
        ArgumentNullException.ThrowIfNull(stream);
        stream.Write(ToByteArray(format));
    }
}
