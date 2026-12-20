using System.Numerics;
using LightShow.Core;
using static LightShow.Effects.Fx;

namespace LightShow.Effects;

/// <summary>A sphere placed in the installation, in one <see cref="ColorEffect.Color"/>: the LEDs inside it light up.
/// Params (all can be keyframed or follow the music, so the sphere can move, grow and pulse): x, y, z (center), radius,
/// softness (0..1, the share of the radius over which the edge fades out; 0 = hard edge).
/// <para>Center and radius are in <see cref="Unit"/>. Distances are always measured in meters, so the sphere is round
/// in the room even when the installation is not a cube: a percent center is a share of the bounding box per axis, a percent
/// radius is a share of its longest side.</para></summary>
public sealed class SphereEffect : ColorEffect
{
    public SphereEffect() => Defaults(("x", 0.5f), ("y", 0.5f), ("z", 0.5f), ("radius", 0.25f), ("softness", 0.2f));

    public CoordinateUnit Unit { get; set; } = CoordinateUnit.Percent;

    /// <summary>True lights only a shell around the surface, softness × radius thick in total (half inside, half outside),
    /// brightest on the surface. With softness 0 the shell has no thickness and nothing lights up.</summary>
    public bool Shell { get; set; }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var center = Units.ToMeters(new Vector3(P("x", c, localTime), P("y", c, localTime), P("z", c, localTime)), Unit, g);
        float radius = Units.LengthToMeters(P("radius", c, localTime), Unit, g);
        float fade = Sat(P("softness", c, localTime)) * radius; // meters
        if (!(radius > 0f)) return; // also NaN
        for (int i = 0; i < g.Count; i++)
        {
            float d = Vector3.Distance(g.Position[i], center);
            float alpha = Shell ? fade > 0f ? Smooth(1f - MathF.Abs(d - radius) / (fade / 2f)) : 0f
                : fade > 0f ? Smooth((radius - d) / fade)
                : d <= radius ? 1f : 0f;
            output[i] = Px(Color, alpha);
        }
    }
}
