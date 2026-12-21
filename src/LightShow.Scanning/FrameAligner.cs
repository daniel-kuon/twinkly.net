using System.Numerics;

namespace LightShow.Scanning;

/// <summary>2D similarity: <c>Apply(p) = Scale · R(Rotation) · p + Translation</c>, rotation in radians about the pixel origin.</summary>
public readonly record struct Similarity2D(float Scale, float Rotation, Vector2 Translation)
{
    public static readonly Similarity2D Identity = new(1, 0, Vector2.Zero);

    public Vector2 Apply(Vector2 p)
    {
        var (sin, cos) = MathF.SinCos(Rotation);
        return new Vector2(Scale * (cos * p.X - sin * p.Y), Scale * (sin * p.X + cos * p.Y)) + Translation;
    }

    public Similarity2D Inverse()
    {
        var inverse = new Similarity2D(1 / Scale, -Rotation, Vector2.Zero);
        return inverse with { Translation = -inverse.Apply(Translation) };
    }

    /// <summary>The least-squares similarity that takes each <c>From</c> to its <c>To</c>. One pair, or pairs that all
    /// start at one point, give a plain shift.</summary>
    public static Similarity2D Fit(IReadOnlyList<(Vector2 From, Vector2 To)> pairs)
    {
        Vector2 from = Vector2.Zero, to = Vector2.Zero;
        foreach (var (p, q) in pairs) (from, to) = (from + p / pairs.Count, to + q / pairs.Count);
        double dot = 0, cross = 0, norm = 0;
        foreach (var pair in pairs)
        {
            Vector2 p = pair.From - from, q = pair.To - to;
            dot += p.X * q.X + p.Y * q.Y;
            cross += p.X * q.Y - p.Y * q.X;
            norm += p.LengthSquared();
        }
        if (norm == 0) return Identity with { Translation = to - from };
        var turn = new Similarity2D((float)(Math.Sqrt(dot * dot + cross * cross) / norm), (float)Math.Atan2(cross, dot), Vector2.Zero);
        return turn with { Translation = to - turn.Apply(from) };
    }
}

public static class FrameAligner
{
    // Hand shake between two frames of one stop is small. Limiting the search to it keeps the number of
    // hypotheses low and rules out absurd alignments. Widen for footage that moves more.
    private const double MinScale = 0.8, MaxScale = 1.25, MaxRotationTan = 0.268; // tan 15 degrees
    private const double MinInlierFraction = 0.7;
    // A sample that reaches the inlier target is not trusted on its own: a few more samples get the chance to beat it.
    private const int Trials = 40, TrialsAfterSuccess = 4, Seed = 12345;

    /// <summary>
    /// The similarity that maps <paramref name="moving"/> points onto <paramref name="reference"/> points,
    /// or null if no motion within 0.8–1.25x scale and ±15° rotation puts at least 70 % of the moving points
    /// (and at least 3) within <paramref name="inlierPx"/> of a reference point. No correspondences are
    /// needed and <paramref name="moving"/> may be a subset of <paramref name="reference"/> (a pattern frame
    /// shows about half the LEDs). Deterministic.
    /// <para>
    /// RANSAC on 2-point samples: a random moving pair is tried against every reference pair it could
    /// correspond to, hypotheses are scored by nearest-neighbour inliers, and the winner is refit by least
    /// squares over its inliers.
    /// </para>
    /// </summary>
    public static Similarity2D? Align(IReadOnlyList<Vector2> reference, IReadOnlyList<Vector2> moving, float inlierPx = 3)
    {
        var need = Math.Max(3, (int)Math.Ceiling(MinInlierFraction * moving.Count));
        if (moving.Count < need || reference.Count < need) return null;

        var grid = new PointGrid(reference);
        var rng = new Random(Seed);
        var order = Enumerable.Range(0, moving.Count).ToArray();
        rng.Shuffle(order);
        var near = new List<int>();

        Fit? best = null;
        var bestCount = 0;
        var bestMotion = float.MaxValue;
        for (int trial = 0, last = Trials; trial < last; trial++)
        {
            if (bestCount >= need) last = Math.Min(last, trial + TrialsAfterSuccess);

            // A baseline near 150 px: long enough to pin down rotation, short enough for few candidates.
            var a = moving[rng.Next(moving.Count)];
            var b = a;
            for (var pick = 0; pick < 8; pick++)
            {
                var candidate = moving[rng.Next(moving.Count)];
                if (b == a || Math.Abs(Vector2.Distance(a, candidate) - 150) < Math.Abs(Vector2.Distance(a, b) - 150)) b = candidate;
            }
            var length = Vector2.Distance(a, b);
            if (length < 1e-3f) continue;

            foreach (var a2 in reference)
            {
                grid.Within(a2 + (b - a), 0.4f * length, near); // covers the scale / rotation limits
                foreach (var j in near)
                {
                    var fit = Fit.FromPairs([(a, a2), (b, reference[j])]);
                    if (!fit.WithinLimits) continue;
                    // On a tie the smaller motion wins: a regular LED layout also fits shifted by one pitch.
                    var count = Count(fit, moving, order, grid, inlierPx, bestCount);
                    var motion = Vector2.DistanceSquared(a, a2);
                    if (count > bestCount || (count == bestCount && motion < bestMotion)) (best, bestCount, bestMotion) = (fit, count, motion);
                }
            }
        }
        if (best is not { } result || bestCount < need) return null;

        var pairs = new List<(Vector2, Vector2)>();
        for (var pass = 0; pass < 3; pass++)
        {
            pairs.Clear();
            foreach (var p in moving)
                if (grid.Nearest(result.Apply(p), inlierPx) is var j and >= 0)
                    pairs.Add((p, reference[j]));
            if (pairs.Count < need) return null;
            result = Fit.FromPairs(pairs);
        }
        return result.WithinLimits ? result.ToSimilarity() : null;
    }

    /// <summary>Inliers of <paramref name="fit"/>, or fewer than <paramref name="toBeat"/> as soon as it cannot reach that.</summary>
    private static int Count(Fit fit, IReadOnlyList<Vector2> moving, int[] order, PointGrid grid, float inlierPx, int toBeat)
    {
        var count = 0;
        for (var k = 0; k < order.Length; k++)
        {
            if (grid.Nearest(fit.Apply(moving[order[k]]), inlierPx) >= 0) count++;
            if (count + order.Length - k - 1 < toBeat) return count;
            // A correct sample puts nearly every point on a reference point; chance hits are a few percent.
            if (k == 11 && count < 6) return count;
        }
        return count;
    }

    /// <summary>p → (A·x − B·y + Tx, B·x + A·y + Ty): a similarity without trigonometry.</summary>
    private readonly record struct Fit(double A, double B, double Tx, double Ty)
    {
        public Vector2 Apply(Vector2 p) => new((float)(A * p.X - B * p.Y + Tx), (float)(B * p.X + A * p.Y + Ty));

        public bool WithinLimits =>
            A > 0 && Math.Abs(B) <= MaxRotationTan * A && A * A + B * B is >= MinScale * MinScale and <= MaxScale * MaxScale;

        public Similarity2D ToSimilarity() =>
            new((float)Math.Sqrt(A * A + B * B), (float)Math.Atan2(B, A), new Vector2((float)Tx, (float)Ty));

        /// <summary>Least-squares similarity taking each From onto its To.</summary>
        public static Fit FromPairs(IReadOnlyList<(Vector2 From, Vector2 To)> pairs)
        {
            double fx = 0, fy = 0, tx = 0, ty = 0;
            foreach (var (from, to) in pairs)
            {
                fx += from.X; fy += from.Y; tx += to.X; ty += to.Y;
            }
            fx /= pairs.Count; fy /= pairs.Count; tx /= pairs.Count; ty /= pairs.Count;

            double dot = 0, cross = 0, norm = 0;
            foreach (var (from, to) in pairs)
            {
                double x = from.X - fx, y = from.Y - fy, u = to.X - tx, v = to.Y - ty;
                dot += x * u + y * v;
                cross += x * v - y * u;
                norm += x * x + y * y;
            }
            if (norm < 1e-9) return new Fit(1, 0, tx - fx, ty - fy);
            double a = dot / norm, b = cross / norm;
            return new Fit(a, b, tx - (a * fx - b * fy), ty - (b * fx + a * fy));
        }
    }
}

/// <summary>Uniform grid over a point set for radius queries.</summary>
internal sealed class PointGrid
{
    private const float Cell = 16;
    private readonly IReadOnlyList<Vector2> _points;
    private readonly Dictionary<(int, int), List<int>> _cells = [];

    public PointGrid(IReadOnlyList<Vector2> points)
    {
        _points = points;
        for (var i = 0; i < points.Count; i++)
        {
            var key = Key(points[i]);
            if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = [];
            list.Add(i);
        }
    }

    private static (int, int) Key(Vector2 p) => ((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Y / Cell));

    /// <summary>Fills <paramref name="result"/> with the indices of all points within <paramref name="radius"/> of <paramref name="p"/>.</summary>
    public void Within(Vector2 p, float radius, List<int> result)
    {
        result.Clear();
        var (x0, y0) = Key(p - new Vector2(radius));
        var (x1, y1) = Key(p + new Vector2(radius));
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                if (_cells.TryGetValue((x, y), out var list))
                    foreach (var i in list)
                        if (Vector2.DistanceSquared(_points[i], p) <= radius * radius)
                            result.Add(i);
    }

    /// <summary>Index of the point nearest to <paramref name="p"/> within <paramref name="radius"/>, or -1.</summary>
    public int Nearest(Vector2 p, float radius)
    {
        var best = -1;
        var bestD2 = radius * radius;
        var (x0, y0) = Key(p - new Vector2(radius));
        var (x1, y1) = Key(p + new Vector2(radius));
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                if (_cells.TryGetValue((x, y), out var list))
                    foreach (var i in list)
                        if (Vector2.DistanceSquared(_points[i], p) is var d2 && d2 <= bestD2)
                            (best, bestD2) = (i, d2);
        return best;
    }
}
