namespace ImageMagick;

/// <summary>The error raised when a picture cannot be read, written or changed.</summary>
public class MagickException : Exception
{
    public MagickException(string message)
        : base(message)
    {
    }

    public MagickException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
