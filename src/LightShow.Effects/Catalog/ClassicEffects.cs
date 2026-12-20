using LightShow.Core;
using static LightShow.Effects.Fx;

namespace LightShow.Effects;

/// <summary>One color everywhere (warm white by default). Params: brightness.</summary>
public sealed class Solid : ColorEffect
{
    public Solid()
    {
        Color = new Rgb(1f, 0.8f, 0.5f);
        Defaults(("brightness", 1f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) =>
        output.Fill(Px(Color, P("brightness", c, localTime)));
}

/// <summary>Comets running along each device's chain in wiring order, one palette color after the other.
/// Params: speed (LEDs/s, negative reverses), spacing (LEDs from one comet to the next).</summary>
public sealed class Chase : PaletteEffect
{
    public Chase()
    {
        PaletteName = "Christmas";
        Defaults(("speed", 8f), ("spacing", 10f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = Pal;
        float travelled = (float)localTime * P("speed", c, localTime), spacing = MathF.Max(P("spacing", c, localTime), 1f);
        for (int i = 0; i < g.Count; i++)
        {
            float x = (g.Ref[i].LocalIndex - travelled) / spacing, f = Frac(x);
            // Brightest just behind the head, fading along the tail; the head itself ramps up over one LED so it glides instead of stepping.
            output[i] = Px(pal.Sample(MathF.Floor(x) * 0.25f), MathF.Min(f * f * f, (1f - f) * spacing));
        }
    }
}

/// <summary>Soft flakes drifting down slowly.
/// Params: speed (heights/s), density (0..1), scale (flake columns across the installation).</summary>
public sealed class Snowfall : ColorEffect
{
    public Snowfall() => Defaults(("speed", 0.12f), ("density", 0.4f), ("scale", 5f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        float speed = P("speed", c, localTime), density = P("density", c, localTime), scale = P("scale", c, localTime);
        for (int i = 0; i < output.Length; i++)
            output[i] = Px(Color, Fall(c, i, (float)localTime, speed, density, scale, 1f));
    }
}

/// <summary>Fast blue streaks falling.
/// Params: speed (heights/s), density (0..1), scale (streak columns across the installation).</summary>
public sealed class Rain : ColorEffect
{
    public Rain()
    {
        Color = new Rgb(0.3f, 0.55f, 1f);
        Defaults(("speed", 1f), ("density", 0.35f), ("scale", 7f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        float speed = P("speed", c, localTime), density = P("density", c, localTime), scale = P("scale", c, localTime);
        for (int i = 0; i < output.Length; i++)
            output[i] = Px(Color, Fall(c, i, (float)localTime, speed, density, scale, 0.3f));
    }
}

/// <summary>Every LED breathes at its own pace in its own palette color, like candle-lit fairy lights.
/// Params: speed (average breaths/s), min (brightness at the dimmest point, 0..1).</summary>
public sealed class Twinkle : PaletteEffect
{
    public Twinkle()
    {
        PaletteName = "Warm";
        Defaults(("speed", 0.6f), ("min", 0.15f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var pal = Pal;
        float breaths = (float)localTime * P("speed", c, localTime), min = Sat(P("min", c, localTime));
        for (int i = 0; i < output.Length; i++)
        {
            float s = 0.5f + 0.5f * MathF.Sin(Tau * (breaths * (0.5f + Hash(c.Seed, i)) + Hash(c.Seed, i, 1)));
            output[i] = Px(pal.Sample(Hash(c.Seed, i, 2)), min + (1f - min) * s * s);
        }
    }
}

/// <summary>Everything flashes on and off. The default stays at 3 flashes/s, which is also the most a 15 fps device shows cleanly.
/// Params: rate (flashes/s), duty (lit share of each cycle, 0..1).</summary>
public sealed class Strobe : ColorEffect
{
    public Strobe() => Defaults(("rate", 3f), ("duty", 0.35f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) =>
        output.Fill(Px(Color, Frac((float)localTime * P("rate", c, localTime)) < P("duty", c, localTime) ? 1f : 0f));
}
