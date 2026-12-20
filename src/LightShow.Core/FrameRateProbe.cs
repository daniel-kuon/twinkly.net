namespace LightShow.Core;

/// <summary>Test pictures for the visual frame-rate test: play them at rising rates and note the highest rate that
/// still looks right, per change level; <see cref="FrameCostModel.Fit"/> turns those rates into a model.</summary>
public static class FrameRateProbe
{
    private static readonly Rgb[] Colors = [new(1f, 0f, 0f), new(0f, 1f, 0f), new(0f, 0f, 1f)]; // distinct on the wire in every ColorFormat

    /// <summary>
    /// A run of round(<paramref name="changeFraction"/> × <paramref name="pixelCount"/>) neighboring LEDs, split into up
    /// to four blocks of one color each; every frame each block takes the next color (red → green → blue), the other LEDs
    /// stay black. So exactly that many LEDs change between consecutive frames, and a controller that cannot keep up
    /// shows blocks of mixed colors. Frames are never uniform (from two changing LEDs on), so they go out as real-time frames.
    /// </summary>
    /// <param name="seed">Picks where the run starts on the string (it wraps around the end).</param>
    public static IReadOnlyList<Rgb[]> FrameSequence(int pixelCount, double changeFraction, int frames, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelCount);
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        if (!(changeFraction >= 0 && changeFraction <= 1))
            throw new ArgumentOutOfRangeException(nameof(changeFraction), changeFraction, "Must be 0..1.");

        int changing = (int)Math.Round(changeFraction * pixelCount, MidpointRounding.AwayFromZero);
        int block = Math.Max(1, (changing + 3) / 4);
        int start = new Random(seed).Next(pixelCount);

        var result = new Rgb[frames][];
        for (int f = 0; f < frames; f++)
        {
            var frame = result[f] = new Rgb[pixelCount];
            for (int r = 0; r < changing; r++)
                frame[(start + r) % pixelCount] = Colors[(f + r / block) % Colors.Length];
        }
        return result;
    }

    /// <summary>Full white and black in turn, for the solid-color path.</summary>
    public static IReadOnlyList<Rgb> SolidSequence(int frames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        return [.. Enumerable.Range(0, frames).Select(i => i % 2 == 0 ? Rgb.White : Rgb.Black)];
    }
}
