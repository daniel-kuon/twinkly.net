using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Renders a stretch of a timeline to frames, for upload to devices that play back on their own.</summary>
public static class Baker
{
    /// <summary>Renders <paramref name="t"/> from <paramref name="from"/> to <paramref name="to"/> seconds at <paramref name="fps"/>,
    /// without music (music-driven parameters see silence). Works on its own copy of the show and the timeline, so the result
    /// does not depend on what <paramref name="r"/> played before, and playing on with <paramref name="r"/> is not disturbed.</summary>
    /// <param name="r">Supplies the show, the geometry and the seed. Must have been made for the geometry of <paramref name="inst"/>.</param>
    /// <param name="maxFramesSmallestDevice">Most frames the device with the least storage can hold.</param>
    /// <returns>Per device id: the frames, each with one color per pixel in local index order. Every device gets the same number of frames.</returns>
    /// <exception cref="InvalidOperationException">The stretch needs more than <paramref name="maxFramesSmallestDevice"/> frames,
    /// or the show or the timeline contains an effect type that was never registered with <see cref="EffectJson"/>.</exception>
    /// <exception cref="ArgumentException">An LED of <paramref name="inst"/> belongs to no device in <see cref="Installation.Devices"/>,
    /// or lies beyond that device's pixel count.</exception>
    public static IReadOnlyDictionary<string, IReadOnlyList<Rgb[]>> Render(
        ShowRenderer r, Timeline t, double from, double to, double fps, Installation inst, int maxFramesSmallestDevice)
    {
        if (r.Geometry.Count != inst.Leds.Count)
            throw new ArgumentException(
                $"The renderer was made for {r.Geometry.Count} LEDs, but the installation has {inst.Leds.Count}.", nameof(r));

        var pixels = inst.Devices.ToDictionary(d => d.Id, d => d.PixelCount);
        foreach (var led in inst.Leds)
        {
            if (!pixels.TryGetValue(led.Ref.DeviceId, out int pixelCount))
                throw new ArgumentException(
                    $"An LED belongs to device '{led.Ref.DeviceId}', which is not among the installation's devices.", nameof(inst));
            if (led.Ref.LocalIndex < 0 || led.Ref.LocalIndex >= pixelCount)
                throw new ArgumentException(
                    $"An LED is number {led.Ref.LocalIndex} of device '{led.Ref.DeviceId}', which has only {pixelCount} pixels.", nameof(inst));
        }

        int count = Math.Max(0, (int)Math.Ceiling((to - from) * fps - 1e-6));
        if (count > maxFramesSmallestDevice)
            throw new InvalidOperationException(
                $"{to - from:0.##} s at {fps:0.##} fps is {count} frames, but the smallest device holds only {maxFramesSmallestDevice}.");

        // Effects remember what they played (trails, particles, distance travelled), so the live objects are not touched.
        // The copy is made through JSON, which only knows registered effect types.
        var options = ShowStore.Options;
        var effects = r.Show.Timelines.Append(t).Concat(r.Show.Groups.Select(g => g.Content))
            .SelectMany(timeline => timeline.Tracks).SelectMany(track => track.Clips).Select(clip => clip.Content)
            .Concat(r.Show.Scenes.SelectMany(scene => scene.Layers).Select(layer => layer.Content));
        if (effects.FirstOrDefault(e => e != null && !EffectJson.IsRegistered(e.GetType())) is { } unknown)
            throw new InvalidOperationException(
                $"Cannot bake: the show uses the effect type {unknown.GetType().Name}, which is not registered. " +
                $"Call EffectJson.Register<{unknown.GetType().Name}>(\"a name\") once at startup.");
        var show = JsonSerializer.Deserialize<Show>(JsonSerializer.Serialize(r.Show, options), options)!;
        var timeline = JsonSerializer.Deserialize<Timeline>(JsonSerializer.Serialize(t, options), options)!;
        // Frames may be far apart at low fps; replaying after each jump would cost far more than stepping through.
        var renderer = new ShowRenderer(show, r.Geometry, r.Seed) { StepThroughGaps = true };

        var frames = inst.Devices.ToDictionary(d => d.Id, _ => new List<Rgb[]>(count));
        var frame = new Rgb[inst.Leds.Count];
        for (int f = 0; f < count; f++)
        {
            renderer.RenderTimeline(timeline, from + f / fps, MusicFrame.Silent, frame);
            foreach (var d in inst.Devices) frames[d.Id].Add(new Rgb[d.PixelCount]);
            for (int i = 0; i < frame.Length; i++)
                frames[inst.Leds[i].Ref.DeviceId][^1][inst.Leds[i].Ref.LocalIndex] = frame[i];
        }
        return frames.ToDictionary(d => d.Key, d => (IReadOnlyList<Rgb[]>)d.Value);
    }
}
