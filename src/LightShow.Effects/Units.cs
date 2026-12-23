using System.Numerics;

namespace LightShow.Effects;

/// <summary>How a position or size in a shape or spatial mask is given.</summary>
public enum CoordinateUnit
{
    /// <summary>0..1 of the installation's bounding box (the normalized coordinates of <see cref="LedGeometry.Normalized"/>):
    /// carries over to another installation.</summary>
    Percent,
    /// <summary>Meters, as scanned (<see cref="LedGeometry.Position"/>).</summary>
    Meters,
}

/// <summary>Converts positions and lengths between a <see cref="CoordinateUnit"/> and normalized (0..1 bounding box) coordinates.
/// Positions convert per axis. A length converts by the longest side of the bounding box on every axis, so 0.2 percent is the
/// same distance in meters whichever way it points. Nothing here returns NaN for a flat or empty installation.</summary>
public static class Units
{
    public static Vector3 ToNormalized(Vector3 v, CoordinateUnit u, LedGeometry g)
    {
        if (u == CoordinateUnit.Percent) return v;
        var size = g.Max - g.Min;
        return new Vector3(Norm(v.X, g.Min.X, size.X), Norm(v.Y, g.Min.Y, size.Y), Norm(v.Z, g.Min.Z, size.Z));

        // Same rule as LedGeometry.Normalized: an axis with no extent maps to 0.5.
        static float Norm(float v, float min, float size) => size > 0f ? (v - min) / size : 0.5f;
    }

    /// <summary>Meters divided by the longest side of the bounding box (0 if the box has no size); percent as given.</summary>
    public static float LengthToNormalized(float length, CoordinateUnit u, LedGeometry g)
    {
        if (u == CoordinateUnit.Percent) return length;
        float longest = Longest(g);
        return longest > 0f ? length / longest : 0f;
    }

    public static Vector3 FromNormalized(Vector3 v, CoordinateUnit u, LedGeometry g) =>
        u == CoordinateUnit.Percent ? v : g.Min + v * (g.Max - g.Min);

    /// <summary>Percent (0..1 inside the bounding box) to meters; meters as given.</summary>
    public static Vector3 ToMeters(Vector3 v, CoordinateUnit u, LedGeometry g) =>
        u == CoordinateUnit.Meters ? v : FromNormalized(v, CoordinateUnit.Meters, g);

    /// <summary>Percent of the longest side of the bounding box to meters; meters as given.</summary>
    public static float LengthToMeters(float length, CoordinateUnit u, LedGeometry g) =>
        u == CoordinateUnit.Meters ? length : length * Longest(g);

    private static float Longest(LedGeometry g)
    {
        var size = g.Max - g.Min;
        return MathF.Max(size.X, MathF.Max(size.Y, size.Z));
    }
}
