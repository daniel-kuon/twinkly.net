using LightShow.Core;

namespace LightShow.Effects;

public static class Compositor
{
    /// <summary>Renders the active layers bottom-up (ascending <see cref="Layer.Priority"/>, list order on ties)
    /// over black into <paramref name="output"/>, one entry per LED of <c>c.Geometry</c>.</summary>
    public static void Compose(IEnumerable<(Layer layer, double localTime)> active, EffectContext c, Span<Rgb> output)
    {
        var g = c.Geometry;
        if (output.Length != g.Count)
            throw new ArgumentException($"Output needs {g.Count} entries, got {output.Length}.", nameof(output));

        output.Fill(Rgb.Black);
        var rendered = new Rgba[g.Count];
        foreach (var (layer, localTime) in active.Where(a => a.layer.Enabled).OrderBy(a => a.layer.Priority))
        {
            Array.Clear(rendered);
            layer.Content.Render(c, localTime, output, rendered);
            for (int i = 0; i < rendered.Length; i++)
            {
                var px = rendered[i];
                float a = px.A * layer.Opacity * (layer.Mask?.Weight(g, i) ?? 1f);
                if (!(a > 0f)) continue;
                var rgb = new Rgb(px.R, px.G, px.B);
                output[i] = layer.Blend == BlendMode.Add ? output[i] + rgb * a : Rgb.Lerp(output[i], rgb, MathF.Min(a, 1f));
            }
        }
        for (int i = 0; i < output.Length; i++)
            output[i] = output[i].Clamp01();
    }
}
