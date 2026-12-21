using System.Numerics;
using System.Text.Json.Serialization;
using LightShow.Core;
using static LightShow.Effects.Fx;

namespace LightShow.Effects;

/// <summary>The whole installation glows dimly and flares on every beat, colors drifting slowly through the palette.
/// Params: floor (brightness between beats, 0..1), colorSpeed (palette lengths/s).</summary>
public sealed class BeatPulse : PaletteEffect
{
    public BeatPulse()
    {
        PaletteName = "Warm";
        Defaults(("floor", 0.1f), ("colorSpeed", 0.05f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float floor = Sat(P("floor", c, localTime)), shift = Phase("colorSpeed", c, localTime);
        float alpha = floor + (1f - floor) * c.Music.BeatPulse;
        for (int i = 0; i < g.Count; i++)
            output[i] = Px(pal.Sample(shift + g.Height[i] * 0.2f), alpha);
    }
}

/// <summary>Bass lights the bottom, mids the middle, treble the top, blending in between; palette runs bottom to top.
/// Params: gain.</summary>
public sealed class SpectrumByHeight : PaletteEffect
{
    public SpectrumByHeight() => Defaults(("gain", 1.2f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        var m = c.Music;
        float gain = P("gain", c, localTime);
        for (int i = 0; i < g.Count; i++)
        {
            float h = g.Height[i];
            // Bands are centered at 1/6, 1/2 and 5/6 of the height.
            float level = h < 0.5f ? float.Lerp(m.Bass, m.Mid, Sat((h - 1f / 6f) * 3f)) : float.Lerp(m.Mid, m.Treble, Sat((h - 0.5f) * 3f));
            output[i] = Px(pal.Sample(h * 0.66f), level * gain);
        }
    }
}

/// <summary>A level meter: lit from the bottom up to the current loudness (by height, not LED count); with "Rainbow", green at the bottom to red at the top.
/// Params: gain, softness (height of the fading edge, 0..1).</summary>
public sealed class VuFill : PaletteEffect
{
    public VuFill() => Defaults(("gain", 1f), ("softness", 0.05f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        float level = Sat(c.Music.Level * P("gain", c, localTime)), softness = MathF.Max(P("softness", c, localTime), 1e-3f);
        for (int i = 0; i < g.Count; i++)
            output[i] = Px(pal.Sample((1f - g.Height[i]) / 3f), (level - g.Height[i]) / softness);
    }
}

/// <summary>Every beat throws a shell of light out from a center that fades as the beat decays.
/// Params: x, y, z (the center, 0..1 of the bounding box), size (radius reached when the beat has died away, normalized), width (shell thickness), colorSpeed (palette lengths/s).</summary>
public sealed class BeatBurst : PaletteEffect
{
    public BeatBurst() => Defaults(("x", 0.5f), ("y", 0.5f), ("z", 0.5f), ("size", 1f), ("width", 0.25f), ("colorSpeed", 0.1f));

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
        float pulse = Sat(c.Music.BeatPulse), width = P("width", c, localTime);
        float radius = (1f - pulse) * P("size", c, localTime);
        var color = PalFor(c).Sample(Phase("colorSpeed", c, localTime));
        var center = CenterNow(c, localTime);
        for (int i = 0; i < g.Count; i++)
            output[i] = Px(color, Shell(g.Normalized[i], center, radius, width) * pulse);
    }
}
