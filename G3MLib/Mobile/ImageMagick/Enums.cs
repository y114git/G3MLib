namespace ImageMagick;

/// <summary>The picture formats the Android stand-in for Magick.NET reads or writes.</summary>
public enum MagickFormat
{
    Unknown,
    Png,
    Png32,
    Jpeg,
    Bmp,
    Gif,
    WebP,
    Dds,
    Rgba,
    Bgra,
}

/// <summary>The color spaces a picture can be read in. Pictures here are always sRGB.</summary>
public enum ColorSpace
{
    sRGB,
}

/// <summary>What <see cref="MagickImage.Alpha"/> does with the alpha channel.</summary>
public enum AlphaOption
{
    Set,
}

/// <summary>How a pixel between two source pixels is worked out.</summary>
public enum PixelInterpolateMethod
{
    Bilinear,
    Nearest,
}

/// <summary>How a picture is drawn onto another.</summary>
public enum CompositeOperator
{
    Copy,
    Over,
}

public enum StorageType
{
    Char,
}

public enum PixelMapping
{
    RGBA,
    BGRA,
}

/// <summary>What a GIF viewer does with a frame before it draws the next one.</summary>
public enum GifDisposeMethod
{
    Undefined,
    None,
    Background,
    Previous,
}

public enum CompressionMethod
{
    NoCompression,
}
