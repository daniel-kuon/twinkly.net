using System.Buffers;
using LightShow.Core;

namespace LightShow.Effects;

public static class Compositor
{
    /// <summary>Renders the active layers bottom-up (ascending <see cref="Layer.Priority"/>, list order on ties)
    /// over black into <paramref name="output"/>, one entry per LED of <c>c.Geometry</c>.</summary>
    public static void Compose(IEnumerable<(Layer layer, double localTime)> active, EffectContext c, Span<Rgb> output)
    {
        CheckLength(c, output.Length);
        output.Fill(Rgb.Black);
        Blend(active, c, output, default);
        for (int i = 0; i < output.Length; i++)
            output[i] = output[i].Clamp01();
    }

    /// <summary>Like <see cref="Compose"/>, but over nothing instead of black: LEDs no layer touched stay transparent, so the
    /// result can itself be laid over something else. Colors are straight (not multiplied by alpha).
    /// A <see cref="BlendMode.Replace"/> layer covers by its alpha. A <see cref="BlendMode.Add"/> layer only adds light, so it
    /// covers no more than is needed to carry that light: alpha is at least the brightest channel. Where a <see cref="Modifier"/>
    /// takes light away (a ball that fell from there) it uncovers in the same measure.</summary>
    public static void ComposeRgba(IEnumerable<(Layer layer, double localTime)> active, EffectContext c, Span<Rgba> output)
    {
        CheckLength(c, output.Length);
        // Blended like Compose, with the light kept apart from how much of the LED is covered.
        // Rented, not allocated: this runs for every step of every group and designed effect.
        var lightArray = ArrayPool<Rgb>.Shared.Rent(output.Length);
        var coverArray = ArrayPool<float>.Shared.Rent(output.Length);
        try
        {
            Span<Rgb> light = lightArray.AsSpan(0, output.Length);
            Span<float> cover = coverArray.AsSpan(0, output.Length);
            light.Clear();
            cover.Clear();
            Blend(active, c, light, cover);
            for (int i = 0; i < output.Length; i++)
            {
                float a = cover[i];
                var color = a > 0f ? (light[i] * (1f / a)).Clamp01() : Rgb.Black;
                output[i] = new Rgba(color.R, color.G, color.B, a);
            }
        }
        finally
        {
            ArrayPool<Rgb>.Shared.Return(lightArray);
            ArrayPool<float>.Shared.Return(coverArray);
        }
    }

    private static void CheckLength(EffectContext c, int length)
    {
        if (length != c.Geometry.Count)
            throw new ArgumentException($"Output needs {c.Geometry.Count} entries, got {length}.", "output");
    }

    /// <param name="light">The picture as it looks over black.</param>
    /// <param name="cover">Per LED, how much of what lies under the whole stack is hidden (0..1); empty if not wanted.</param>
    private static void Blend(IEnumerable<(Layer layer, double localTime)> active, EffectContext c, Span<Rgb> light, Span<float> cover)
    {
        var g = c.Geometry;
        // Rented: at 16 bytes per LED a new array per call lands on the large object heap just above 5000 LEDs.
        var array = ArrayPool<Rgba>.Shared.Rent(g.Count);
        try
        {
            Blend(active, c, light, cover, array.AsSpan(0, g.Count));
        }
        finally
        {
            ArrayPool<Rgba>.Shared.Return(array);
        }
    }

    private static void Blend(IEnumerable<(Layer layer, double localTime)> active, EffectContext c, Span<Rgb> light, Span<float> cover,
        Span<Rgba> rendered)
    {
        var g = c.Geometry;
        foreach (var (layer, localTime) in active.Where(a => a.layer.Enabled).OrderBy(a => a.layer.Priority))
        {
            rendered.Clear();
            double length = c.Length;
            if (layer.Seconds > 0) c.Length = layer.Seconds;
            layer.Content.Render(c, localTime, light, rendered);
            c.Length = length;
            for (int i = 0; i < rendered.Length; i++)
            {
                var px = rendered[i];
                float a = px.A * layer.Opacity * (layer.Mask?.Weight(g, i) ?? 1f);
                if (!(a > 0f)) continue;
                var rgb = new Rgb(px.R, px.G, px.B);
                if (layer.WhiteLight)
                {
                    // Neutral gray as bright as the brightest channel (HSV value), so a pure red or blue stays at full
                    // brightness: the encoder then puts it on the white LEDs where there are any.
                    float y = MathF.Max(rgb.R, MathF.Max(rgb.G, rgb.B));
                    rgb = new Rgb(y, y, y);
                }
                bool add = layer.Blend == BlendMode.Add;
                a = add ? a : MathF.Min(a, 1f);
                float was = Brightness(light[i]);
                light[i] = add ? light[i] + rgb * a : Rgb.Lerp(light[i], rgb, a);
                if (cover.IsEmpty) continue;
                float now = MathF.Min(Brightness(light[i]), 1f);
                cover[i] = !add && layer.Content is Modifier ? (now < was ? cover[i] * (now / was) : MathF.Max(cover[i], now))
                    : add ? MathF.Max(cover[i], now)
                    : cover[i] + (1f - cover[i]) * a;
            }
        }

        static float Brightness(Rgb c) => MathF.Max(c.R, MathF.Max(c.G, c.B));
    }
}
