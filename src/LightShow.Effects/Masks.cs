using System.Numerics;
using System.Text.Json.Serialization;

namespace LightShow.Effects;

public enum Axis { X, Y, Z }

/// <summary>Limits a layer to part of the installation. Spatial masks use normalized (0..1 bounding box)
/// coordinates so they survive a rescan.</summary>
[JsonPolymorphic]
[JsonDerivedType(typeof(SliceMask), "slice")]
[JsonDerivedType(typeof(BoxMask), "box")]
[JsonDerivedType(typeof(SphereMask), "sphere")]
[JsonDerivedType(typeof(HeightBandMask), "heightBand")]
[JsonDerivedType(typeof(AngleSectorMask), "angleSector")]
[JsonDerivedType(typeof(ChainRangeMask), "chainRange")]
public abstract record Mask
{
    /// <returns>0..1 multiplier on the layer's alpha for LED <paramref name="i"/>.</returns>
    public abstract float Weight(LedGeometry g, int i);

    private protected static float If(bool inside) => inside ? 1f : 0f;
}

/// <summary>A slab perpendicular to <paramref name="Axis"/>, centered at <paramref name="Position"/>, <paramref name="Thickness"/> wide in total.</summary>
public sealed record SliceMask(Axis Axis, float Position, float Thickness) : Mask
{
    public override float Weight(LedGeometry g, int i)
    {
        var p = g.Normalized[i];
        float v = Axis switch { Axis.X => p.X, Axis.Y => p.Y, _ => p.Z };
        return If(MathF.Abs(v - Position) <= Thickness / 2f);
    }
}

public sealed record BoxMask(Vector3 Min, Vector3 Max) : Mask
{
    public override float Weight(LedGeometry g, int i)
    {
        var p = g.Normalized[i];
        return If(p.X >= Min.X && p.Y >= Min.Y && p.Z >= Min.Z && p.X <= Max.X && p.Y <= Max.Y && p.Z <= Max.Z);
    }
}

public sealed record SphereMask(Vector3 Center, float Radius) : Mask
{
    public override float Weight(LedGeometry g, int i) =>
        If(Vector3.DistanceSquared(g.Normalized[i], Center) <= Radius * Radius);
}

public sealed record HeightBandMask(float From, float To) : Mask
{
    public override float Weight(LedGeometry g, int i) => If(g.Height[i] >= From && g.Height[i] <= To);
}

/// <summary>Counter-clockwise from <paramref name="FromRad"/> to <paramref name="ToRad"/> (both -π..π); From &gt; To crosses ±π.</summary>
public sealed record AngleSectorMask(float FromRad, float ToRad) : Mask
{
    public override float Weight(LedGeometry g, int i)
    {
        float a = g.Angle[i];
        return If(FromRad <= ToRad ? a >= FromRad && a <= ToRad : a >= FromRad || a <= ToRad);
    }
}

/// <summary>LEDs <paramref name="From"/>..<paramref name="To"/> (inclusive local indices) of one device.</summary>
public sealed record ChainRangeMask(string DeviceId, int From, int To) : Mask
{
    public override float Weight(LedGeometry g, int i) =>
        If(g.Ref[i].DeviceId == DeviceId && g.Ref[i].LocalIndex >= From && g.Ref[i].LocalIndex <= To);
}
