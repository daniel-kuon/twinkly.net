using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Leaves a fading afterglow behind everything below it.
/// Params: decay (share of the brightness left after one second, 0..1).</summary>
public sealed class Trail : Modifier
{
    private Rgb[] _glow = [];

    public Trail() => Defaults(("decay", 0.2f));

    protected override void Clear() => _glow = [];

    /// <summary>Time until the glow has faded below one step of an 8-bit channel (decay^t &lt; 1/255); a seek may be off by that much.</summary>
    public override double GetMemorySeconds() => MaxParam("decay") switch
    {
        <= 0 => 0,
        < 1 and var decay => Math.Log(1 / 255.0) / Math.Log(decay),
        _ => double.PositiveInfinity, // never fades (or unknown)
    };

    protected override void Advance(EffectContext c, long step, ReadOnlySpan<Rgb> below)
    {
        if (_glow.Length != below.Length) _glow = new Rgb[below.Length];
        float keep = MathF.Pow(Fx.Sat(P("decay", c, step * StepSeconds)), (float)StepSeconds);
        for (int i = 0; i < _glow.Length; i++) _glow[i] = Max(below[i], _glow[i] * keep);
    }

    protected override void Draw(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        // Only LEDs the glow brightens are touched; the rest stay transparent.
        for (int i = 0; i < Math.Min(output.Length, _glow.Length); i++)
        {
            var lit = Max(below[i], _glow[i]);
            if (lit != below[i]) output[i] = Fx.Px(lit, 1f);
        }
    }

    private static Rgb Max(Rgb a, Rgb b) => new(MathF.Max(a.R, b.R), MathF.Max(a.G, b.G), MathF.Max(a.B, b.B));
}
