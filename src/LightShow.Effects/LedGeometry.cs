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
        Format = new ColorFormat[count];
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
    /// <summary>Color format of the LED's device. An LED whose device is not in <see cref="Installation.Devices"/> counts as
    /// <see cref="ColorFormat.Rgb"/>.</summary>
    public ColorFormat[] Format { get; }
    /// <summary>The installation's named device groups (group name → device ids), copied when the geometry was built.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> DeviceGroups { get; private init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Per LED: indices of its 6 nearest LEDs (fewer if there are fewer LEDs), nearest first. Built on first use.</summary>
    public int[][] Neighbors => field ??= BuildNeighbors();

    // Uniform grid over the bounding box for Nearest: the LEDs of cell c are _cellLeds[_cellStart[c].._cellStart[c + 1]], ascending.
    private Vector3 _gridMin, _gridMax;
    private float _cell;
    private int _nx, _ny, _nz;
    private int[]? _cellStart, _cellLeds;

    /// <summary>Index of the LED closest to <paramref name="p"/> (meters); the lowest index on a tie, -1 without LEDs.</summary>
    public int Nearest(Vector3 p)
    {
        if (Count == 0) return -1;
        if (_cellStart == null) BuildGrid();
        var (start, leds) = (_cellStart!, _cellLeds!);

        // q is the point of the box closest to p. Cells are searched in growing cubes around q's cell; an LED in ring r of
        // them has r − 1 whole cells between it and q, so it is at least sqrt(((r − 1) × cell)² + |p − q|²) from p,
        // and the search can stop once it has found something closer than that.
        var q = Vector3.Clamp(p, _gridMin, _gridMax);
        float outside = Vector3.DistanceSquared(p, q);
        if (!float.IsFinite(outside)) return 0;
        int cx = CellIndex(q.X, _gridMin.X, _nx), cy = CellIndex(q.Y, _gridMin.Y, _ny), cz = CellIndex(q.Z, _gridMin.Z, _nz);

        int nearest = -1;
        float best = float.MaxValue;
        int rings = Math.Max(_nx, Math.Max(_ny, _nz));
        for (int r = 0; r < rings; r++)
        {
            float reach = (r - 1) * _cell * 0.999f; // a little short, for rounding when LEDs were put into cells
            if (r > 1 && best < reach * reach + outside) break;
            for (int z = Math.Max(cz - r, 0); z <= Math.Min(cz + r, _nz - 1); z++)
            for (int y = Math.Max(cy - r, 0); y <= Math.Min(cy + r, _ny - 1); y++)
            {
                // Only the shell of the cube is new; inside it, a row adds just its two end cells.
                bool whole = Math.Abs(z - cz) == r || Math.Abs(y - cy) == r;
                for (int x = cx - r; x <= cx + r; x += whole ? 1 : Math.Max(2 * r, 1))
                {
                    if (x < 0 || x >= _nx) continue;
                    int cell = (z * _ny + y) * _nx + x;
                    for (int k = start[cell]; k < start[cell + 1]; k++)
                    {
                        int i = leds[k];
                        float d = Vector3.DistanceSquared(Position[i], p);
                        if (d < best || d == best && i < nearest) (best, nearest) = (d, i);
                    }
                }
            }
        }
        return nearest;
    }

    private int CellIndex(float v, float min, int n) => Math.Clamp((int)((v - min) / _cell), 0, n - 1);

    private void BuildGrid()
    {
        _gridMin = _gridMax = Position[0];
        foreach (var p in Position) (_gridMin, _gridMax) = (Vector3.Min(_gridMin, p), Vector3.Max(_gridMax, p));
        var size = _gridMax - _gridMin;

        // Cells about as wide as LEDs are apart: the edge of a cube holding one LED if they filled the box evenly,
        // then widened until there are at most a few cells per LED (LEDs on a line or a surface leave most of the box empty).
        float longest = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
        (_cell, _nx, _ny, _nz) = (1f, 1, 1, 1); // one cell for all if a position is not a number
        if (float.IsFinite(longest))
        {
            _cell = MathF.Max(longest / Count, 1e-6f);
            while (true)
            {
                (_nx, _ny, _nz) = ((int)(size.X / _cell) + 1, (int)(size.Y / _cell) + 1, (int)(size.Z / _cell) + 1);
                if ((long)_nx * _ny * _nz <= 4L * Count + 8) break;
                _cell *= 1.26f; // doubles the cell volume
            }
        }

        var start = new int[_nx * _ny * _nz + 1];
        var cellOf = new int[Count];
        for (int i = 0; i < Count; i++)
        {
            var p = Position[i];
            cellOf[i] = (CellIndex(p.Z, _gridMin.Z, _nz) * _ny + CellIndex(p.Y, _gridMin.Y, _ny)) * _nx + CellIndex(p.X, _gridMin.X, _nx);
            start[cellOf[i] + 1]++;
        }
        for (int c = 0; c < start.Length - 1; c++) start[c + 1] += start[c];
        var leds = new int[Count];
        var next = start[..^1];
        for (int i = 0; i < Count; i++) leds[next[cellOf[i]]++] = i;
        (_cellLeds, _cellStart) = (leds, start);
    }

    public static LedGeometry From(Installation inst)
    {
        var leds = inst.Leds;
        var g = new LedGeometry(leds.Count)
        {
            DeviceGroups = inst.DeviceGroups.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.ToArray()),
        };
        if (g.Count == 0) return g;

        var formats = new Dictionary<string, ColorFormat>();
        foreach (var d in inst.Devices) formats[d.Id] = d.Format;

        Vector3 min = leds[0].Position, max = min;
        for (int i = 0; i < g.Count; i++)
        {
            g.Position[i] = leds[i].Position;
            g.Ref[i] = leds[i].Ref;
            g.Format[i] = formats.GetValueOrDefault(leds[i].Ref.DeviceId, ColorFormat.Rgb);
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
