namespace LightShow.Scanning;

/// <summary>8-bit grayscale image, row-major.</summary>
public sealed class GrayImage
{
    public GrayImage(int width, int height, byte[] pixels)
    {
        if (width < 0 || height < 0 || pixels.Length != width * height)
            throw new ArgumentException($"Expected {width}x{height} pixels, got {pixels.Length}.", nameof(pixels));
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }
    /// <summary>The same picture in colour (BGRA, 4 bytes a pixel) to look at, if the camera gave one; never used for measuring.</summary>
    public byte[]? Bgra { get; init; }

    public byte this[int x, int y] => Pixels[y * Width + x];
}
