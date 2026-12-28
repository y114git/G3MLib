namespace ImageMagick;

/// <summary>A color with red, green, blue and alpha values.</summary>
public interface IMagickColor<TQuantumType>
{
    TQuantumType A { get; set; }

    TQuantumType B { get; set; }

    TQuantumType G { get; set; }

    TQuantumType R { get; set; }

    byte[] ToByteArray();
}

/// <summary>A color of four 8-bit values; the alpha is straight, 255 is opaque.</summary>
public class MagickColor : IMagickColor<byte>, IEquatable<IMagickColor<byte>>
{
    public MagickColor(byte red, byte green, byte blue, byte alpha)
    {
        R = red;
        G = green;
        B = blue;
        A = alpha;
    }

    public byte A { get; set; }

    public byte B { get; set; }

    public byte G { get; set; }

    public byte R { get; set; }

    public static MagickColor FromRgba(byte red, byte green, byte blue, byte alpha) => new(red, green, blue, alpha);

    public byte[] ToByteArray() => [R, G, B, A];

    public bool Equals(IMagickColor<byte>? other) => other is not null && R == other.R && G == other.G && B == other.B && A == other.A;

    public override bool Equals(object? obj) => Equals(obj as IMagickColor<byte>);

    public override int GetHashCode() => HashCode.Combine(R, G, B, A);

    public static bool operator ==(MagickColor? left, MagickColor? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(MagickColor? left, MagickColor? right) => !(left == right);
}

/// <summary>The common named colors, with the values of Magick.NET. Each call gives a new color, which the caller may change.</summary>
public static class MagickColors
{
    public static MagickColor Black => new(0, 0, 0, 255);

    public static MagickColor Blue => new(0, 0, 255, 255);

    public static MagickColor Cyan => new(0, 255, 255, 255);

    public static MagickColor Gray => new(128, 128, 128, 255);

    public static MagickColor Green => new(0, 128, 0, 255);

    public static MagickColor Lime => new(0, 255, 0, 255);

    public static MagickColor Magenta => new(255, 0, 255, 255);

    public static MagickColor Red => new(255, 0, 0, 255);

    public static MagickColor Transparent => new(0, 0, 0, 0);

    public static MagickColor White => new(255, 255, 255, 255);

    public static MagickColor Yellow => new(255, 255, 0, 255);
}
