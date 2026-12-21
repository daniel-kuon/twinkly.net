namespace LightShow.Core;

/// <summary>Test pictures for the visual frame-rate test: play them at rising rates and note the highest rate that
/// still looks right, per change level; <see cref="FrameCostModel.Fit"/> turns those rates into a model.</summary>
public static class FrameRateProbe
{
    /// <summary>
    /// round(<paramref name="changeFraction"/> × <paramref name="pixelCount"/>) LEDs, spread evenly over the string,
    /// are full white in the even frames and off in the odd ones; all other LEDs stay off. So exactly that many LEDs
    /// change between consecutive frames, and a controller that cannot keep up shows colored LEDs or a wrong on/off
    /// pattern. The off frames (and at 100 % the white ones) are uniform: send them through an output in
    /// <see cref="OutputMode.FramesOnly"/> to keep them on the real-time path.
    /// </summary>
    /// <param name="seed">Picks which LED is the first of the changing ones.</param>
    public static IReadOnlyList<Rgb[]> FrameSequence(int pixelCount, double changeFraction, int frames, int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelCount);
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        if (!(changeFraction >= 0 && changeFraction <= 1))
            throw new ArgumentOutOfRangeException(nameof(changeFraction), changeFraction, "Must be 0..1.");

        int changing = (int)Math.Round(changeFraction * pixelCount, MidpointRounding.AwayFromZero);
        int start = new Random(seed).Next(pixelCount);

        var result = new Rgb[frames][];
        for (int f = 0; f < frames; f++)
        {
            var frame = result[f] = new Rgb[pixelCount]; // black
            if (f % 2 != 0) continue;
            for (long k = 0; k < changing; k++)
                frame[(start + k * pixelCount / changing) % pixelCount] = Rgb.White;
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
