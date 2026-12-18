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
public class MagickColor : IMagickColor<byte>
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
}

/// <summary>The named colors the library uses. Each call gives a new color, which the caller may change.</summary>
public static class MagickColors
{
    public static MagickColor Black => new(0, 0, 0, 255);

    public static MagickColor Transparent => new(0, 0, 0, 0);

    public static MagickColor White => new(255, 255, 255, 255);
}
