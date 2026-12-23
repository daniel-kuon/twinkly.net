using LightShow.Scanning;

namespace LightShow.App.Platform;

/// <summary>The pixel work camera sources share: plane to gray image, turning upright, frame difference.</summary>
public static class FrameOps
{
    /// <summary>The gray image in an image plane whose rows are <paramref name="rowStride"/> bytes apart (the Y plane of a
    /// YUV camera frame has padding after each row; the last row may come without it).</summary>
    public static GrayImage FromPlane(ReadOnlySpan<byte> plane, int width, int height, int rowStride, int pixelStride = 1)
    {
        var pixels = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            var row = plane.Slice(y * rowStride, (width - 1) * pixelStride + 1);
            if (pixelStride == 1) row.CopyTo(pixels.AsSpan(y * width));
            else
                for (int x = 0; x < width; x++) pixels[y * width + x] = row[x * pixelStride];
        }
        return new GrayImage(width, height, pixels);
    }

    /// <summary>A YUV 4:2:0 camera frame in colour (BGRA). <paramref name="y"/> is the full-size brightness plane without
    /// padding; the colour planes have a quarter of the pixels, with the given strides.</summary>
    public static byte[] ToBgra(ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, int width, int height, int rowStride, int pixelStride)
    {
        var to = new byte[width * height * 4];
        for (int row = 0, i = 0; row < height; row++)
            for (int x = 0; x < width; x++, i++)
            {
                int c = row / 2 * rowStride + x / 2 * pixelStride, l = y[i], cb = u[c] - 128, cr = v[c] - 128; // JPEG range, as Android's cameras give it
                to[4 * i] = (byte)Math.Clamp(l + (454 * cb >> 8), 0, 255);
                to[4 * i + 1] = (byte)Math.Clamp(l - (88 * cb + 183 * cr >> 8), 0, 255);
                to[4 * i + 2] = (byte)Math.Clamp(l + (359 * cr >> 8), 0, 255);
                to[4 * i + 3] = 255;
            }
        return to;
    }

    /// <summary>A BGRA picture turned clockwise by 0, 90, 180 or 270 degrees, as <see cref="Rotate"/>.</summary>
    public static byte[] RotateBgra(byte[] bgra, int width, int height, int degreesClockwise)
    {
        int turn = ((degreesClockwise % 360) + 360) % 360;
        if (turn == 0) return bgra;
        var from = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(bgra.AsSpan());
        var turned = new byte[bgra.Length];
        var to = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(turned.AsSpan());
        for (int y = 0, i = 0; y < height; y++)
            for (int x = 0; x < width; x++, i++)
                to[turn switch { 90 => x * height + (height - 1 - y), 180 => from.Length - 1 - i, 270 => (width - 1 - x) * height + y,
                    _ => throw new ArgumentException("Only quarter turns.", nameof(degreesClockwise)) }] = from[i];
        return turned;
    }

    /// <summary>The image turned clockwise by 0, 90, 180 or 270 degrees.</summary>
    public static GrayImage Rotate(GrayImage src, int degreesClockwise)
    {
        int w = src.Width, h = src.Height;
        var from = src.Pixels;
        var to = new byte[from.Length];
        switch (((degreesClockwise % 360) + 360) % 360)
        {
            case 0: return src;
            case 90: // (x, y) -> (h-1-y, x)
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++) to[x * h + (h - 1 - y)] = from[y * w + x];
                return new GrayImage(h, w, to);
            case 180:
                for (int i = 0; i < from.Length; i++) to[from.Length - 1 - i] = from[i];
                return new GrayImage(w, h, to);
            case 270: // (x, y) -> (y, w-1-x)
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++) to[(w - 1 - x) * h + y] = from[y * w + x];
                return new GrayImage(h, w, to);
            default: throw new ArgumentException("Only quarter turns.", nameof(degreesClockwise));
        }
    }

    /// <summary>Clockwise degrees to turn a camera sensor's picture so it stands upright on the screen.</summary>
    /// <param name="sensorOrientation">Android's SENSOR_ORIENTATION: 0, 90, 180 or 270.</param>
    /// <param name="displayRotation">Degrees the display is turned from the device's natural orientation (Surface.ROTATION_*).</param>
    public static int UprightRotation(int sensorOrientation, int displayRotation, bool frontFacing) =>
        ((frontFacing ? sensorOrientation + displayRotation : sensorOrientation - displayRotation) % 360 + 360) % 360;

    private const int Block = 8;

    /// <summary>How many pixels differ by more than <paramref name="threshold"/> gray levels; all of them if the sizes differ.</summary>
    /// <param name="where">From <see cref="ChangedBlocks"/>: only pixels in these blocks are looked at.</param>
    public static int ChangedPixels(GrayImage a, GrayImage b, int threshold, bool[]? where = null)
    {
        if (a.Width != b.Width || a.Height != b.Height) return Math.Max(a.Pixels.Length, b.Pixels.Length);
        byte[] p = a.Pixels, q = b.Pixels;
        int n = 0, w = a.Width, bw = (w + Block - 1) / Block;
        for (int y = 0; y < a.Height; y++)
            for (int x = 0, i = y * w; x < w; x++, i++)
                if (Math.Abs(p[i] - q[i]) > threshold && (where == null || where[y / Block * bw + x / Block])) n++;
        return n;
    }

    /// <summary>The 8 x 8 pixel blocks (row-major) in which the two images differ, and the blocks around those: where the
    /// lights are, with room for a camera that moves a little, when given a lit and a dark picture.</summary>
    public static bool[] ChangedBlocks(GrayImage a, GrayImage b, int threshold)
    {
        int w = a.Width, bw = (w + Block - 1) / Block, bh = (a.Height + Block - 1) / Block;
        var blocks = new bool[bw * bh];
        if (b.Width != w || b.Height != a.Height) return blocks;
        for (int y = 0; y < a.Height; y++)
            for (int x = 0, i = y * w; x < w; x++, i++)
            {
                if (Math.Abs(a.Pixels[i] - b.Pixels[i]) <= threshold) continue;
                for (int by = Math.Max(0, y / Block - 1); by <= Math.Min(bh - 1, y / Block + 1); by++)
                    for (int bx = Math.Max(0, x / Block - 1); bx <= Math.Min(bw - 1, x / Block + 1); bx++)
                        blocks[by * bw + bx] = true;
            }
        return blocks;
    }
}
