using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Renders a stretch of a timeline to frames, for upload to devices that play back on their own.</summary>
public static class Baker
{
    /// <summary>Renders <paramref name="t"/> from <paramref name="from"/> to <paramref name="to"/> seconds at <paramref name="fps"/>,
    /// without music (music-driven parameters see silence).</summary>
    /// <param name="r">Must have been made for the geometry of <paramref name="inst"/>.</param>
    /// <param name="maxFramesSmallestDevice">Most frames the device with the least storage can hold.</param>
    /// <returns>Per device id: the frames, each with one color per pixel in local index order. Every device gets the same number of frames.</returns>
    /// <exception cref="InvalidOperationException">The stretch needs more than <paramref name="maxFramesSmallestDevice"/> frames.</exception>
    public static IReadOnlyDictionary<string, IReadOnlyList<Rgb[]>> Render(
        ShowRenderer r, Timeline t, double from, double to, double fps, Installation inst, int maxFramesSmallestDevice)
    {
        if (r.Geometry.Count != inst.Leds.Count)
            throw new ArgumentException(
                $"The renderer was made for {r.Geometry.Count} LEDs, but the installation has {inst.Leds.Count}.", nameof(r));

        int count = Math.Max(0, (int)Math.Ceiling((to - from) * fps - 1e-6));
        if (count > maxFramesSmallestDevice)
            throw new InvalidOperationException(
                $"{to - from:0.##} s at {fps:0.##} fps is {count} frames, but the smallest device holds only {maxFramesSmallestDevice}.");

        var frames = inst.Devices.ToDictionary(d => d.Id, _ => new List<Rgb[]>(count));
        var frame = new Rgb[inst.Leds.Count];
        var (musicAt, stepThrough) = (r.MusicAt, r.StepThroughGaps);
        r.MusicAt = null;
        r.StepThroughGaps = true; // frames may be far apart at low fps; replaying from the clip start for each would be quadratic
        try
        {
            for (int f = 0; f < count; f++)
            {
                r.RenderTimeline(t, from + f / fps, MusicFrame.Silent, frame);
                foreach (var d in inst.Devices) frames[d.Id].Add(new Rgb[d.PixelCount]);
                for (int i = 0; i < frame.Length; i++)
                    frames[inst.Leds[i].Ref.DeviceId][^1][inst.Leds[i].Ref.LocalIndex] = frame[i];
            }
        }
        finally
        {
            (r.MusicAt, r.StepThroughGaps) = (musicAt, stepThrough);
        }
        return frames.ToDictionary(d => d.Key, d => (IReadOnlyList<Rgb[]>)d.Value);
    }
}
