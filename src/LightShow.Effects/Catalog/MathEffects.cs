using System.Numerics;
using System.Text.Json.Serialization;
using LightShow.Core;
using static LightShow.Effects.Fx;

namespace LightShow.Effects;

/// <summary>A soft band of light sweeping through the installation along <see cref="Axis"/>, again and again.
/// Params: speed (sweeps/s, negative reverses), width (fraction of the extent).</summary>
public sealed class PlaneSweep : PaletteEffect
{
    public PlaneSweep()
    {
        PaletteName = "Warm";
        Defaults(("speed", 0.25f), ("width", 0.3f));
    }

    public Axis Axis { get; set; } = Axis.Y;

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float width = MathF.Max(P("width", c, localTime), 1e-3f);
        // Starts and ends fully outside, so the wrap-around is never visible.
        float center = Frac(Phase("speed", c, localTime)) * (1f + 2f * width) - width;
        for (int i = 0; i < g.Count; i++)
        {
            var n = g.Normalized[i];
            float v = Axis switch { Axis.X => n.X, Axis.Y => n.Y, _ => n.Z };
            output[i] = Px(pal.Sample(v), Smooth(1f - MathF.Abs(v - center) / width));
        }
    }
}

/// <summary>Bands of light winding around the vertical axis like a garland, rotating.
/// Params: speed (turns/s), twists (turns of each band from bottom to top), arms (number of bands), width (lit fraction 0..1).</summary>
public sealed class Spiral : PaletteEffect
{
    public Spiral()
    {
        PaletteName = "Warm";
        Defaults(("speed", 0.2f), ("twists", 2.5f), ("arms", 2f), ("width", 0.6f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float t = (float)localTime, twists = P("twists", c, localTime), width = MathF.Max(P("width", c, localTime), 1e-3f);
        float arms = MathF.Max(1f, MathF.Round(P("arms", c, localTime))); // whole number, or there is a seam at ±π
        float turn = Phase("speed", c, localTime);
        for (int i = 0; i < g.Count; i++)
        {
            float phase = Frac((g.Angle[i] / Tau - turn) * arms + g.Height[i] * twists);
            output[i] = Px(pal.Sample(g.Height[i] - t * 0.05f), Smooth(1f - MathF.Abs(phase - 0.5f) * 2f / width));
        }
    }
}

/// <summary>The full color wheel around the vertical axis, rotating.
/// Params: speed (turns/s), twist (hue shift from bottom to top, in turns), saturation.</summary>
public sealed class RainbowAngle : CatalogEffect
{
    public RainbowAngle() => Defaults(("speed", 0.1f), ("twist", 0.3f), ("saturation", 1f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        float turn = Phase("speed", c, localTime), twist = P("twist", c, localTime);
        float saturation = Sat(P("saturation", c, localTime));
        for (int i = 0; i < g.Count; i++)
            output[i] = Px(Rgb.FromHsv(g.Angle[i] / Tau + g.Height[i] * twist - turn, saturation, 1f), 1f);
    }
}

/// <summary>Shells of light growing out of a center and fading as they expand, each in the next palette color.
/// Params: x, y, z (the center, 0..1 of the bounding box), speed (pulses/s), width (shell thickness, normalized).</summary>
public sealed class SpherePulse : PaletteEffect
{
    public SpherePulse() => Defaults(("x", 0.5f), ("y", 0.5f), ("z", 0.5f), ("speed", 0.4f), ("width", 0.25f));

    /// <summary>Only for shows saved before the center became the parameters x, y, z: setting it stores them as constants.
    /// Reads as null, so it is not saved again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Vector3? Center
    {
        get => null;
        set { if (value is { } v) Defaults(("x", v.X), ("y", v.Y), ("z", v.Z)); }
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        float beat = Phase("speed", c, localTime), p = Frac(beat), width = P("width", c, localTime);
        var color = PalFor(c).Sample(MathF.Floor(beat) * 0.17f);
        var center = CenterNow(c, localTime);
        for (int i = 0; i < g.Count; i++)
            output[i] = Px(color, Shell(g.Normalized[i], center, p * (1f + width), width) * (1f - p));
    }
}

/// <summary>Continuous waves running outward from a center (the tree top by default), palette low in the troughs and high on the crests.
/// Params: x, y, z (the center, 0..1 of the bounding box), speed (waves/s), frequency (waves per normalized unit).</summary>
public sealed class Ripples : PaletteEffect
{
    public Ripples()
    {
        PaletteName = "Ice";
        Defaults(("x", 0.5f), ("y", 1f), ("z", 0.5f), ("speed", 0.6f), ("frequency", 2.5f));
    }

    /// <summary>Only for shows saved before the center became the parameters x, y, z: setting it stores them as constants.
    /// Reads as null, so it is not saved again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Vector3? Center
    {
        get => null;
        set { if (value is { } v) Defaults(("x", v.X), ("y", v.Y), ("z", v.Z)); }
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float shift = Phase("speed", c, localTime), frequency = P("frequency", c, localTime);
        var center = CenterNow(c, localTime);
        for (int i = 0; i < g.Count; i++)
        {
            float d = Vector3.Distance(g.Normalized[i], center);
            output[i] = Px(Ramp(pal, 0.5f + 0.5f * MathF.Cos(Tau * (d * frequency - shift))), 1f);
        }
    }
}

/// <summary>Slowly drifting clouds of palette color: aurora with "Ice", plasma with "Rainbow", embers with "Fire".
/// Params: speed (drift, normalized units/s), scale (cloud count across the installation).</summary>
public sealed class Noise3D : PaletteEffect
{
    public Noise3D()
    {
        PaletteName = "Ice";
        Defaults(("speed", 0.15f), ("scale", 2f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float drift = Phase("speed", c, localTime), scale = P("scale", c, localTime);
        for (int i = 0; i < g.Count; i++)
        {
            var n = g.Normalized[i] * scale;
            // Value noise bunches around 0.5; stretch the middle so the whole palette shows.
            output[i] = Px(Ramp(pal, Smooth((Fbm(n.X, n.Y + drift, n.Z + drift * 0.6f, c.Seed) - 0.25f) * 2f)), 1f);
        }
    }
}

/// <summary>Flames licking upward: hot at the bottom, flickering tongues higher up.
/// Params: speed (rise, normalized units/s), scale (flame count across the installation), height (how far up the flames reach, 0..1).</summary>
public sealed class Fire : PaletteEffect
{
    public Fire()
    {
        PaletteName = "Fire";
        Defaults(("speed", 0.6f), ("scale", 3f), ("height", 0.9f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float rise = Phase("speed", c, localTime), scale = P("scale", c, localTime);
        float height = MathF.Max(P("height", c, localTime), 1e-3f);
        for (int i = 0; i < g.Count; i++)
        {
            var n = g.Normalized[i] * scale;
            float heat = Fbm(n.X, n.Y - rise * scale, n.Z, c.Seed) * 1.4f + 0.25f - g.Height[i] / height * 1.1f;
            output[i] = Px(Ramp(pal, heat), 1f);
        }
    }
}

/// <summary>Beams of light circling the vertical axis.
/// Params: speed (turns/s), width (beam half-width, radians), beams (count, evenly spaced).</summary>
public sealed class Lighthouse : ColorEffect
{
    public Lighthouse()
    {
        Color = new Rgb(1f, 0.9f, 0.7f);
        Defaults(("speed", 0.2f), ("width", 0.8f), ("beams", 1f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        float turn = Phase("speed", c, localTime), width = MathF.Max(P("width", c, localTime), 1e-3f);
        float beams = MathF.Max(1f, MathF.Round(P("beams", c, localTime)));
        for (int i = 0; i < g.Count; i++)
        {
            float x = Frac((g.Angle[i] / Tau - turn) * beams);
            float radians = MathF.Min(x, 1f - x) * Tau / beams; // to the nearest beam center
            output[i] = Px(Color, Smooth(1f - radians / width));
        }
    }
}

/// <summary>The palette laid out from bottom to top, optionally scrolling.
/// Params: stretch (how much of the palette spans the height), speed (scroll, palette lengths/s; looks best with a looping palette).</summary>
public sealed class HeightGradient : PaletteEffect
{
    public HeightGradient()
    {
        PaletteName = "Ice";
        Defaults(("stretch", 1f), ("speed", 0f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float scroll = Phase("speed", c, localTime), stretch = P("stretch", c, localTime);
        for (int i = 0; i < g.Count; i++)
            output[i] = Px(pal.Sample(MathF.Min(g.Height[i] * stretch, 0.999f) + scroll), 1f);
    }
}
