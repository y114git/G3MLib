using System.IO;

namespace ImageMagick;

public partial class MagickImage
{
    // Pixels are always kept as four straight-alpha channels, so enabling alpha needs no change.
    public void Alpha(AlphaOption value)
    {
        if (value != AlphaOption.Set)
            throw new NotSupportedException($"Alpha option '{value}' is not available on Android.");
    }
    public IMagickImage<byte> CloneArea(int x, int y, uint width, uint height)
    {
        var (w, h, pixels) = SliceArea(x, y, width, height);
        var clone = new MagickImage(w, h, pixels, Format);
        clone.CopyMetadataFrom(this);
        return clone;
    }

    public void Composite(IMagickImage<byte> image, int x, int y, CompositeOperator compose)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (compose != CompositeOperator.Copy)
            throw new NotSupportedException($"Composite operator '{compose}' is not available on Android.");

        int srcWidth, srcHeight;
        byte[] srcRgba;
        if (image is MagickImage other)
        {
            srcWidth = other.Columns;
            srcHeight = other.Rows;
            srcRgba = other._rgba;
        }
        else
        {
            srcWidth = checked((int)image.Width);
            srcHeight = checked((int)image.Height);
            using var pixels = image.GetPixels();
            srcRgba = pixels.ToByteArray(PixelMapping.RGBA) ?? [];
        }

        var srcStartX = Math.Max(0, -x);
        var srcStartY = Math.Max(0, -y);
        var dstStartX = Math.Max(0, x);
        var dstStartY = Math.Max(0, y);
        var copyWidth = Math.Min(srcWidth - srcStartX, Columns - dstStartX);
        var copyHeight = Math.Min(srcHeight - srcStartY, Rows - dstStartY);
        if (copyWidth <= 0 || copyHeight <= 0)
            return;

        for (var row = 0; row < copyHeight; row++)
        {
            Buffer.BlockCopy(
                srcRgba, ((srcStartY + row) * srcWidth + srcStartX) * 4,
                _rgba, ((dstStartY + row) * Columns + dstStartX) * 4,
                copyWidth * 4);
        }
    }

    public void Crop(IMagickGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var (w, h, pixels) = SliceArea(geometry.X, geometry.Y, geometry.Width, geometry.Height);
        Columns = w;
        Rows = h;
        _rgba = pixels;
    }

    // In ImageMagick, Extent(x, y, w, h) places source pixel (x, y) at (0, 0) on the new w x h canvas, so the picture sits at (-x, -y).
    public void Extent(IMagickGeometry geometry, IMagickColor<byte> backgroundColor)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(backgroundColor);
        var (newWidth, newHeight) = ValidateSize(geometry.Width, geometry.Height);
        var result = new byte[newWidth * newHeight * 4];
        Fill(result, backgroundColor);

        var offsetX = -geometry.X;
        var offsetY = -geometry.Y;
        var srcStartX = Math.Max(0, -offsetX);
        var srcStartY = Math.Max(0, -offsetY);
        var dstStartX = Math.Max(0, offsetX);
        var dstStartY = Math.Max(0, offsetY);
        var copyWidth = Math.Min(Columns - srcStartX, newWidth - dstStartX);
        var copyHeight = Math.Min(Rows - srcStartY, newHeight - dstStartY);
        if (copyWidth > 0 && copyHeight > 0)
        {
            for (var row = 0; row < copyHeight; row++)
            {
                Buffer.BlockCopy(
                    _rgba, ((srcStartY + row) * Columns + srcStartX) * 4,
                    result, ((dstStartY + row) * newWidth + dstStartX) * 4,
                    copyWidth * 4);
            }
        }

        Columns = newWidth;
        Rows = newHeight;
        _rgba = result;
    }
    public void InterpolativeResize(uint width, uint height, PixelInterpolateMethod method)
    {
        if (method != PixelInterpolateMethod.Bilinear)
            throw new NotSupportedException($"Interpolation method '{method}' is not available on Android.");
        var (newWidth, newHeight) = ValidateSize(width, height);
        if (newWidth == Columns && newHeight == Rows)
            return;
        if (Columns == 0 || Rows == 0)
            throw new MagickException("An empty picture cannot be resized.");

        _rgba = Resampler.Bilinear(_rgba, Columns, Rows, newWidth, newHeight);
        Columns = newWidth;
        Rows = newHeight;
    }
    public void Resize(IMagickGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (Columns == 0 || Rows == 0)
            throw new MagickException("An empty picture cannot be resized.");

        int newWidth, newHeight;
        if (geometry.IgnoreAspectRatio)
        {
            (newWidth, newHeight) = ValidateSize(geometry.Width, geometry.Height);
        }
        else
        {
            if (geometry.Width == 0 && geometry.Height == 0)
                throw new MagickException("Resize needs a non-zero width or height.");
            var scaleX = geometry.Width > 0 ? (double)geometry.Width / Columns : double.PositiveInfinity;
            var scaleY = geometry.Height > 0 ? (double)geometry.Height / Rows : double.PositiveInfinity;
            var scale = Math.Min(scaleX, scaleY);
            var maxPixels = Array.MaxLength / 4;
            var scaledWidth = Math.Max(1.0, Math.Round(Columns * scale));
            var scaledHeight = Math.Max(1.0, Math.Round(Rows * scale));
            if (scaledWidth > maxPixels || scaledHeight > maxPixels || (long)scaledWidth * (long)scaledHeight > maxPixels)
                throw new MagickException("The resized picture is too large.");
            newWidth = (int)scaledWidth;
            newHeight = (int)scaledHeight;
        }

        if (newWidth == Columns && newHeight == Rows)
            return;

        _rgba = Resampler.Mitchell(_rgba, Columns, Rows, newWidth, newHeight);
        Columns = newWidth;
        Rows = newHeight;
    }

    public void SetBitDepth(uint value)
    {
        if (value != 8)
            throw new NotSupportedException($"Bit depth {value} is not available on Android.");
        Depth = 8;
    }

    public void SetCompression(CompressionMethod value)
    {
        _settings.Compression = value;
    }

    // No profiles or comments are kept on the picture, so Strip has nothing to remove.
    public void Strip()
    {
    }
    private (int Width, int Height, byte[] Rgba) SliceArea(int x, int y, uint width, uint height)
    {
        if (width == 0 || height == 0)
            throw new MagickException("The area has no size.");

        var left = Math.Max(0, x);
        var top = Math.Max(0, y);
        var right = (int)Math.Min(Columns, (long)x + width);
        var bottom = (int)Math.Min(Rows, (long)y + height);
        var sliceWidth = right - left;
        var sliceHeight = bottom - top;
        if (sliceWidth <= 0 || sliceHeight <= 0)
            throw new MagickException("The area is outside the picture.");

        var result = new byte[sliceWidth * sliceHeight * 4];
        for (var row = 0; row < sliceHeight; row++)
        {
            Buffer.BlockCopy(
                _rgba, ((top + row) * Columns + left) * 4,
                result, row * sliceWidth * 4,
                sliceWidth * 4);
        }

        return (sliceWidth, sliceHeight, result);
    }
    private static void Fill(byte[] rgba, IMagickColor<byte> color)
    {
        if (color.R == 0 && color.G == 0 && color.B == 0 && color.A == 0)
            return;

        for (var i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = color.R;
            rgba[i + 1] = color.G;
            rgba[i + 2] = color.B;
            rgba[i + 3] = color.A;
        }
    }
}
