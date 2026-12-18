using System.IO;

namespace ImageMagick;

public partial class MagickImage
{
    public byte[] ToByteArray() => PictureCodec.Encode(Columns, Rows, _rgba, Format);

    public byte[] ToByteArray(MagickFormat format) => PictureCodec.Encode(Columns, Rows, _rgba, format);

    public void Write(Stream stream) => Write(stream, Format);

    public void Write(Stream stream, MagickFormat format)
    {
        ArgumentNullException.ThrowIfNull(stream);
        stream.Write(PictureCodec.Encode(Columns, Rows, _rgba, format));
    }
}
