using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Softens what is below by mixing each LED with the average of its nearest LEDs.
/// Params: amount (0 = unchanged, 1 = the neighbors' average).</summary>
public sealed class Spread : Modifier
{
    public Spread() => Defaults(("amount", 0.5f));

    public override double GetMemorySeconds() => 0; // only looks at the current frame

    protected override void Clear() { }
    protected override void Advance(EffectContext c, long step, ReadOnlySpan<Rgb> below) { }

    protected override void Draw(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        float amount = Fx.Sat(P("amount", c, localTime));
        var neighbors = c.Geometry.Neighbors;
        for (int i = 0; i < output.Length; i++)
        {
            var mean = Rgb.Black;
            foreach (int n in neighbors[i]) mean += below[n];
            if (neighbors[i].Length > 0) mean *= 1f / neighbors[i].Length;
            var mixed = Rgb.Lerp(below[i], neighbors[i].Length > 0 ? mean : below[i], amount);
            if (mixed != below[i]) output[i] = Fx.Px(mixed, 1f); // unchanged LEDs stay transparent
        }
    }
}
