using System.Numerics;
using System.Text.Json.Serialization;
using LightShow.Core;

namespace LightShow.Effects;

public enum Axis { X, Y, Z }

/// <summary>Limits a layer to part of the installation. Spatial masks use normalized (0..1 bounding box)
/// coordinates so they survive a rescan; slice, box and sphere can be given in meters instead (<see cref="CoordinateUnit"/>).</summary>
[JsonPolymorphic]
[JsonDerivedType(typeof(SliceMask), "slice")]
[JsonDerivedType(typeof(BoxMask), "box")]
[JsonDerivedType(typeof(SphereMask), "sphere")]
[JsonDerivedType(typeof(HeightBandMask), "heightBand")]
[JsonDerivedType(typeof(AngleSectorMask), "angleSector")]
[JsonDerivedType(typeof(ChainRangeMask), "chainRange")]
[JsonDerivedType(typeof(DeviceSetMask), "deviceSet")]
[JsonDerivedType(typeof(DeviceCapabilityMask), "deviceCapability")]
[JsonDerivedType(typeof(DeviceGroupMask), "deviceGroup")]
[JsonDerivedType(typeof(AllMask), "all")]
public abstract record Mask
{
    /// <returns>0..1 multiplier on the layer's alpha for LED <paramref name="i"/>.</returns>
    public abstract float Weight(LedGeometry g, int i);

    private protected static float If(bool inside) => inside ? 1f : 0f;

    /// <summary>LED <paramref name="i"/> in the coordinates a mask with this unit is given in.</summary>
    private protected static Vector3 At(LedGeometry g, int i, CoordinateUnit unit) =>
        unit == CoordinateUnit.Meters ? g.Position[i] : g.Normalized[i];
}

// Slice, box and sphere carry a unit. Percent (the default, and what a file without a unit means) compares in the normalized
// 0..1 bounding box, as these masks always did. Meters compares the scanned positions, so a meters sphere is round in the room.

/// <summary>A slab perpendicular to <paramref name="Axis"/>, centered at <paramref name="Position"/>, <paramref name="Thickness"/> wide in total.</summary>
public sealed record SliceMask(Axis Axis, float Position, float Thickness, CoordinateUnit Unit = CoordinateUnit.Percent) : Mask
{
    public override float Weight(LedGeometry g, int i)
    {
        var p = At(g, i, Unit);
        float v = Axis switch { Axis.X => p.X, Axis.Y => p.Y, _ => p.Z };
        return If(MathF.Abs(v - Position) <= Thickness / 2f);
    }
}

public sealed record BoxMask(Vector3 Min, Vector3 Max, CoordinateUnit Unit = CoordinateUnit.Percent) : Mask
{
    public override float Weight(LedGeometry g, int i)
    {
        var p = At(g, i, Unit);
        return If(p.X >= Min.X && p.Y >= Min.Y && p.Z >= Min.Z && p.X <= Max.X && p.Y <= Max.Y && p.Z <= Max.Z);
    }
}

/// <summary>In percent this is a sphere in the normalized box, so an ellipsoid in the room unless the installation is a cube;
/// <see cref="SphereEffect"/> and the meters unit give a round one.</summary>
public sealed record SphereMask(Vector3 Center, float Radius, CoordinateUnit Unit = CoordinateUnit.Percent) : Mask
{
    public override float Weight(LedGeometry g, int i) =>
        If(Vector3.DistanceSquared(At(g, i, Unit), Center) <= Radius * Radius);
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

/// <summary>What a device's LEDs can show, derived from its <see cref="ColorFormat"/>.</summary>
[Flags]
public enum DeviceCapability
{
    None = 0,
    /// <summary>Real white LEDs: <see cref="ColorFormat.Rgbw"/>, <see cref="ColorFormat.Aww"/>.</summary>
    WhiteChannel = 1,
    /// <summary>Any color: <see cref="ColorFormat.Rgb"/>, <see cref="ColorFormat.Rgbw"/>.</summary>
    FullColor = 2,
}

// The device masks never fail on a device or group the installation does not have: those LEDs just get weight 0,
// so a show made for one installation plays on another. A list that is null in an imported file counts as empty.

/// <summary>All LEDs of the listed devices.</summary>
public sealed record DeviceSetMask(IReadOnlyList<string> DeviceIds) : Mask
{
    public override float Weight(LedGeometry g, int i) => If(DeviceIds?.Contains(g.Ref[i].DeviceId) == true);
}

/// <summary>LEDs of devices that have all of the <paramref name="Required"/> capabilities, e.g. real white LEDs.</summary>
public sealed record DeviceCapabilityMask(DeviceCapability Required) : Mask
{
    public override float Weight(LedGeometry g, int i)
    {
        var has = g.Format[i] switch
        {
            ColorFormat.Rgbw => DeviceCapability.WhiteChannel | DeviceCapability.FullColor,
            ColorFormat.Aww => DeviceCapability.WhiteChannel,
            _ => DeviceCapability.FullColor,
        };
        return If((has & Required) == Required);
    }
}

/// <summary>LEDs of the devices in the installation's device group <paramref name="GroupName"/>; none if it has no such group.</summary>
public sealed record DeviceGroupMask(string GroupName) : Mask
{
    public override float Weight(LedGeometry g, int i) =>
        If(GroupName != null && g.DeviceGroups.TryGetValue(GroupName, out var ids) && ids.Contains(g.Ref[i].DeviceId));
}

/// <summary>Where all of <paramref name="Masks"/> apply: the product of their weights (1 without masks).</summary>
public sealed record AllMask(IReadOnlyList<Mask> Masks) : Mask
{
    public override float Weight(LedGeometry g, int i)
    {
        float w = 1f;
        foreach (var m in Masks ?? [])
            if (m != null) w *= m.Weight(g, i);
        return w;
    }
}
