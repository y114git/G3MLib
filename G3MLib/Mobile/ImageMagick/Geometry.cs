namespace ImageMagick;

/// <summary>A size and an offset, as the picture operations take them.</summary>
public interface IMagickGeometry
{
    bool IgnoreAspectRatio { get; set; }

    uint Height { get; set; }

    uint Width { get; set; }

    int X { get; set; }

    int Y { get; set; }
}

public class MagickGeometry : IMagickGeometry
{
    public MagickGeometry(uint width, uint height)
    {
        Width = width;
        Height = height;
    }

    public MagickGeometry(int x, int y, uint width, uint height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public bool IgnoreAspectRatio { get; set; }

    public uint Height { get; set; }

    public uint Width { get; set; }

    public int X { get; set; }

    public int Y { get; set; }
}
