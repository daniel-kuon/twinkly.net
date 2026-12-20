using System.Numerics;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Per-LED spatial data effects render against. Index i matches <see cref="Installation.Leds"/> order.</summary>
public sealed class LedGeometry
{
    private const int NeighborCount = 6;

    private LedGeometry(int count)
    {
        Count = count;
        Position = new Vector3[count];
        Normalized = new Vector3[count];
        Radius = new float[count];
        Angle = new float[count];
        Height = new float[count];
        Ref = new LedRef[count];
    }

    public int Count { get; }
    /// <summary>Meters, as scanned.</summary>
    public Vector3[] Position { get; }
    /// <summary>Position mapped to 0..1 inside the bounding box; an axis with no extent maps to 0.5.</summary>
    public Vector3[] Normalized { get; }
    /// <summary>Horizontal distance from the vertical axis through the bounding-box center, 0..1 (1 = farthest LED).</summary>
    public float[] Radius { get; }
    /// <summary>Angle around that vertical axis, radians, -π..π: atan2(z, x).</summary>
    public float[] Angle { get; }
    /// <summary>Same as <c>Normalized[i].Y</c>.</summary>
    public float[] Height { get; }
    public LedRef[] Ref { get; }

    /// <summary>Per LED: indices of its 6 nearest LEDs (fewer if there are fewer LEDs), nearest first. Built on first use.</summary>
    public int[][] Neighbors => field ??= BuildNeighbors();

    public static LedGeometry From(Installation inst)
    {
        var leds = inst.Leds;
        var g = new LedGeometry(leds.Count);
        if (g.Count == 0) return g;

        Vector3 min = leds[0].Position, max = min;
        for (int i = 0; i < g.Count; i++)
        {
            g.Position[i] = leds[i].Position;
            g.Ref[i] = leds[i].Ref;
            min = Vector3.Min(min, leds[i].Position);
            max = Vector3.Max(max, leds[i].Position);
        }

        var size = max - min;
        var center = (min + max) / 2f;
        float maxRadius = 0f;
        for (int i = 0; i < g.Count; i++)
        {
            var p = g.Position[i];
            g.Normalized[i] = new Vector3(Norm(p.X, min.X, size.X), Norm(p.Y, min.Y, size.Y), Norm(p.Z, min.Z, size.Z));
            g.Height[i] = g.Normalized[i].Y;
            float dx = p.X - center.X, dz = p.Z - center.Z;
            g.Angle[i] = MathF.Atan2(dz, dx);
            g.Radius[i] = MathF.Sqrt(dx * dx + dz * dz);
            maxRadius = MathF.Max(maxRadius, g.Radius[i]);
        }
        if (maxRadius > 0f)
            for (int i = 0; i < g.Count; i++)
                g.Radius[i] /= maxRadius;
        return g;

        static float Norm(float v, float min, float size) => size > 0f ? (v - min) / size : 0.5f;
    }

    // ponytail: brute-force O(n²) scan with a sort per LED, run once. Fine up to ~2000 LEDs; use a spatial grid beyond that.
    private int[][] BuildNeighbors()
    {
        var result = new int[Count][];
        var distance = new float[Count];
        var order = new int[Count];
        for (int i = 0; i < Count; i++)
        {
            for (int j = 0; j < Count; j++)
            {
                order[j] = j;
                distance[j] = j == i ? float.NegativeInfinity : Vector3.DistanceSquared(Position[i], Position[j]);
            }
            // Ties break by index so the result is deterministic; self sorts first and is skipped.
            Array.Sort(order, (a, b) => distance[a] != distance[b] ? distance[a].CompareTo(distance[b]) : a.CompareTo(b));
            result[i] = order[1..Math.Min(Count, NeighborCount + 1)];
        }
        return result;
    }
}
