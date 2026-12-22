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
    /// <summary>Corners of the bounding box of all LEDs, meters; both zero without LEDs.</summary>
    public Vector3 Min { get; private set; }
    public Vector3 Max { get; private set; }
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
    public int[][] Neighbors => _neighbors ??= BuildNeighbors();

    // Both are built on first use and published with one reference write, so first calls from several threads at once
    // are safe: at worst the same table is built more than once.
    private volatile int[][]? _neighbors;
    private volatile Grid? _grid;

    /// <summary>Uniform grid over the bounding box for <see cref="Nearest"/>: the LEDs of cell c are
    /// <c>Leds[Start[c]..Start[c + 1]]</c>, ascending. Never changed once built.</summary>
    private sealed record Grid(Vector3 Min, Vector3 Max, float Cell, int Nx, int Ny, int Nz, int[] Start, int[] Leds)
    {
        public int CellOf(Vector3 p) => (Index(p.Z, Min.Z, Nz) * Ny + Index(p.Y, Min.Y, Ny)) * Nx + Index(p.X, Min.X, Nx);
        public int Index(float v, float min, int n) => Math.Clamp((int)((v - min) / Cell), 0, n - 1);
    }

    /// <summary>Index of the LED closest to <paramref name="p"/> (meters); the lowest index on a tie, -1 without LEDs.</summary>
    public int Nearest(Vector3 p)
    {
        if (Count == 0) return -1;
        var grid = _grid ??= BuildGrid();
        var (start, leds, nx, ny, nz) = (grid.Start, grid.Leds, grid.Nx, grid.Ny, grid.Nz);

        // q is the point of the box closest to p. Cells are searched in growing cubes around q's cell; an LED in ring r of
        // them has r − 1 whole cells between it and q, so it is at least sqrt(((r − 1) × cell)² + |p − q|²) from p,
        // and the search can stop once it has found something closer than that.
        var q = Vector3.Clamp(p, grid.Min, grid.Max);
        float outside = Vector3.DistanceSquared(p, q);
        if (!float.IsFinite(outside)) return 0;
        int cx = grid.Index(q.X, grid.Min.X, nx), cy = grid.Index(q.Y, grid.Min.Y, ny), cz = grid.Index(q.Z, grid.Min.Z, nz);

        int nearest = -1;
        float best = float.MaxValue;
        int rings = Math.Max(nx, Math.Max(ny, nz));
        for (int r = 0; r < rings; r++)
        {
            float reach = (r - 1) * grid.Cell * 0.999f; // a little short, for rounding when LEDs were put into cells
            if (r > 1 && best < reach * reach + outside) break;
            for (int z = Math.Max(cz - r, 0); z <= Math.Min(cz + r, nz - 1); z++)
            for (int y = Math.Max(cy - r, 0); y <= Math.Min(cy + r, ny - 1); y++)
            {
                // Only the shell of the cube is new; inside it, a row adds just its two end cells.
                bool whole = Math.Abs(z - cz) == r || Math.Abs(y - cy) == r;
                for (int x = cx - r; x <= cx + r; x += whole ? 1 : Math.Max(2 * r, 1))
                {
                    if (x < 0 || x >= nx) continue;
                    int cell = (z * ny + y) * nx + x;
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

    private Grid BuildGrid()
    {
        Vector3 min = Position[0], max = min;
        foreach (var p in Position) (min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
        var size = max - min;

        // Cells about as wide as LEDs are apart: the edge of a cube holding one LED if they filled the box evenly,
        // then widened until there are at most a few cells per LED (LEDs on a line or a surface leave most of the box empty).
        float longest = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
        var (cell, nx, ny, nz) = (1f, 1, 1, 1); // one cell for all if a position is not a number
        if (float.IsFinite(longest))
        {
            cell = MathF.Max(longest / Count, 1e-6f);
            while (true)
            {
                (nx, ny, nz) = ((int)(size.X / cell) + 1, (int)(size.Y / cell) + 1, (int)(size.Z / cell) + 1);
                if ((long)nx * ny * nz <= 4L * Count + 8) break;
                cell *= 1.26f; // doubles the cell volume
            }
        }

        var start = new int[nx * ny * nz + 1];
        var leds = new int[Count];
        var grid = new Grid(min, max, cell, nx, ny, nz, start, leds);
        var cellOf = new int[Count];
        for (int i = 0; i < Count; i++)
        {
            cellOf[i] = grid.CellOf(Position[i]);
            start[cellOf[i] + 1]++;
        }
        for (int c = 0; c < start.Length - 1; c++) start[c + 1] += start[c];
        var next = start[..^1];
        for (int i = 0; i < Count; i++) leds[next[cellOf[i]]++] = i;
        return grid; // filled completely before anyone else can see it
    }

    public static LedGeometry From(Installation inst)
    {
        var leds = inst.Leds;
        var g = new LedGeometry(leds.Count)
        {
            // A file from elsewhere may say null for the groups or for one group's list: both count as empty.
            DeviceGroups = (inst.DeviceGroups ?? []).ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)(kv.Value?.ToArray() ?? [])),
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

        (g.Min, g.Max) = (min, max);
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

    // ponytail: brute-force O(n²) scan that keeps the 6 nearest so far, run once: about 25 ms at 5000 LEDs.
    // Search the rings of the grid Nearest uses beyond 20 000.
    private int[][] BuildNeighbors()
    {
        var position = Position;
        var result = new int[Count][];
        int keep = Math.Min(Count - 1, NeighborCount);
        Span<float> distance = stackalloc float[NeighborCount];
        for (int i = 0; i < Count; i++)
        {
            var nearest = result[i] = new int[keep];
            int found = 0;
            for (int j = 0; j < Count; j++)
            {
                if (j == i) continue;
                float d = Vector3.DistanceSquared(position[i], position[j]);
                // An LED without a position is the farthest of all. As NaN it would compare neither way and keep the
                // place it was first put in.
                if (float.IsNaN(d)) d = float.MaxValue;
                // Ties break by index so the result is deterministic: a later LED never moves ahead of one equally far.
                if (found == keep && !(d < distance[keep - 1])) continue;
                int at = found < keep ? found++ : keep - 1;
                for (; at > 0 && d < distance[at - 1]; at--) (distance[at], nearest[at]) = (distance[at - 1], nearest[at - 1]);
                (distance[at], nearest[at]) = (d, j);
            }
        }
        return result;
    }
}
