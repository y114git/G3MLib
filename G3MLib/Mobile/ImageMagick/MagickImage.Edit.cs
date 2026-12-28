using System.IO;
using System.Runtime.InteropServices;

namespace ImageMagick;

public partial class MagickImage
{
    // Pixels are always kept as four straight-alpha channels, so enabling alpha needs no change.
    public void Alpha(AlphaOption value)
    {
        if (value != AlphaOption.Set)
            throw new NotSupportedException($"Alpha option '{value}' is not available on Android.");
    }

    /// <summary>A picture of exactly the asked size. Outside of this one the nearest edge pixel is repeated.</summary>
    public IMagickImage<byte> CloneArea(int x, int y, uint width, uint height)
    {
        if (width == 0 || height == 0)
            throw new MagickException("The area has no size.");

        var (w, h) = (checked((int)width), checked((int)height));
        var pixels = new byte[checked(w * h * 4)];
        var source = MemoryMarshal.Cast<byte, uint>(_rgba);
        var target = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
        // The columns of the area that lie on the picture
        var from = (int)Math.Clamp(-(long)x, 0, w);
        var to = (int)Math.Clamp((long)Columns - x, from, w);
        for (var row = 0; row < h; row++)
        {
            var line = source.Slice((int)Math.Clamp((long)y + row, 0, Rows - 1) * Columns, Columns);
            var cut = target.Slice(row * w, w);
            cut[..from].Fill(line[0]);
            if (to > from) line.Slice(x + from, to - from).CopyTo(cut[from..]);
            cut[to..].Fill(line[^1]);
        }

        var clone = new MagickImage(w, h, pixels, Format);
        clone.CopyMetadataFrom(this);
        return clone;
    }

    public void Composite(IMagickImage<byte> image, int x, int y, CompositeOperator compose)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (compose is not (CompositeOperator.Copy or CompositeOperator.Over))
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
            var source = srcRgba.AsSpan(((srcStartY + row) * srcWidth + srcStartX) * 4, copyWidth * 4);
            var target = _rgba.AsSpan(((dstStartY + row) * Columns + dstStartX) * 4, copyWidth * 4);
            Draw(source, target, compose);
        }
    }

    private static void Draw(ReadOnlySpan<byte> source, Span<byte> target, CompositeOperator compose)
    {
        if (compose is not (CompositeOperator.Copy or CompositeOperator.Over))
            throw new NotSupportedException($"Composite operator '{compose}' is not available on Android.");
        if (compose == CompositeOperator.Copy)
        {
            source.CopyTo(target);
            return;
        }

        for (var i = 0; i < source.Length; i += 4)
        {
            var sourceAlpha = source[i + 3] / 255.0;
            var targetShare = target[i + 3] / 255.0 * (1 - sourceAlpha);
            var alpha = sourceAlpha + targetShare;
            for (var c = 0; c < 3; c++)
                target[i + c] = alpha == 0 ? (byte)0 : (byte)((source[i + c] * sourceAlpha + target[i + c] * targetShare) / alpha + 0.5);
            target[i + 3] = (byte)(alpha * 255 + 0.5);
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

    public void Crop(uint width, uint height) => Crop(new MagickGeometry(width, height));

    /// <summary>What is left without the edges that have the color of their corner; null when nothing is.</summary>
    public IMagickGeometry? BoundingBox
    {
        get
        {
            RequirePixels();
            // As in ImageMagick, the left and top edge compare with the top left corner, the right edge with the top right one and the bottom edge with the bottom left one
            var topLeft = PixelAt(0, 0);
            var topRight = PixelAt(Columns - 1, 0);
            var bottomLeft = PixelAt(0, Rows - 1);
            var (left, top, right, bottom) = (Columns, Rows, Columns == 1 ? 1 : 0, Rows == 1 ? 1 : 0);
            for (var y = 0; y < Rows; y++)
            {
                for (var x = 0; x < Columns; x++)
                {
                    var pixel = PixelAt(x, y);
                    if (pixel != topLeft)
                    {
                        left = Math.Min(left, x);
                        top = Math.Min(top, y);
                    }

                    if (pixel != topRight)
                        right = Math.Max(right, x);
                    if (pixel != bottomLeft)
                        bottom = Math.Max(bottom, y);
                }
            }

            if (right == 0 || bottom == 0 || left == Columns)
                return null;
            // Two flat halves leave nothing between the edges; ImageMagick then takes the right and bottom edge as the size
            return right < left || bottom < top
                ? new MagickGeometry(left, top, (uint)right, (uint)bottom)
                : new MagickGeometry(left, top, (uint)(right - left + 1), (uint)(bottom - top + 1));
        }
    }

    public void Trim()
    {
        if (BoundingBox is { } box)
        {
            Crop(box);
            return;
        }

        (Columns, Rows, _rgba) = (1, 1, [255, 255, 255, 0]);
    }

    public void Border(uint size)
    {
        var (width, height) = ValidateSize(Width + 2 * size, Height + 2 * size);
        using var framed = new MagickImage(BorderColor ?? MagickColors.Transparent, (uint)width, (uint)height);
        framed.Composite(this, (int)size, (int)size, Compose);
        (Columns, Rows, _rgba) = (width, height, framed._rgba);
    }

    // A picture has no offset on a larger canvas here.
    public void ResetPage()
    {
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
        for (var row = 0; copyWidth > 0 && row < copyHeight; row++)
        {
            var source = _rgba.AsSpan(((srcStartY + row) * Columns + srcStartX) * 4, copyWidth * 4);
            Draw(source, result.AsSpan(((dstStartY + row) * newWidth + dstStartX) * 4, copyWidth * 4), Compose);
        }

        Columns = newWidth;
        Rows = newHeight;
        _rgba = result;
    }

    // Like Magick.NET, the size is a box to fit in: the picture keeps its proportions.
    public void InterpolativeResize(uint width, uint height, PixelInterpolateMethod method)
    {
        RequirePixels();
        var (newWidth, newHeight) = FitSize(width, height);
        if (newWidth == Columns && newHeight == Rows)
            return;

        _rgba = method switch
        {
            PixelInterpolateMethod.Bilinear => Resampler.Bilinear(_rgba, Columns, Rows, newWidth, newHeight),
            PixelInterpolateMethod.Nearest => Resampler.Nearest(_rgba, Columns, Rows, newWidth, newHeight),
            _ => throw new NotSupportedException($"Interpolation method '{method}' is not available on Android."),
        };
        Columns = newWidth;
        Rows = newHeight;
    }
    public void Resize(IMagickGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        RequirePixels();
        var (newWidth, newHeight) = geometry.IgnoreAspectRatio
            ? ValidateSize(geometry.Width, geometry.Height)
            : FitSize(geometry.Width, geometry.Height);
        if (newWidth == Columns && newHeight == Rows)
            return;

        _rgba = Resampler.Resize(_rgba, Columns, Rows, newWidth, newHeight);
        Columns = newWidth;
        Rows = newHeight;
    }

    private void RequirePixels()
    {
        if (Columns == 0 || Rows == 0)
            throw new MagickException("The picture is empty.");
    }

    // The largest size with the picture's proportions that fits in the box; a side of 0 sets no limit.
    private (int Width, int Height) FitSize(uint width, uint height)
    {
        if (width == 0 && height == 0)
            throw new MagickException("Resize needs a non-zero width or height.");
        var scale = Math.Min(width > 0 ? (double)width / Columns : double.PositiveInfinity, height > 0 ? (double)height / Rows : double.PositiveInfinity);
        return ValidateSize(Scaled(Columns), Scaled(Rows));

        uint Scaled(int side) => (uint)Math.Clamp(Math.Floor(side * scale + 0.5), 1, uint.MaxValue);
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
    // All fully clear pixels count as the same color.
    private uint PixelAt(int x, int y)
    {
        var pixel = MemoryMarshal.Read<uint>(_rgba.AsSpan((y * Columns + x) * 4));
        return pixel >> 24 == 0 ? 0 : pixel;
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
