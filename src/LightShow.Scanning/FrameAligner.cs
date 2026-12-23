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

    /// <summary>This one first, then <paramref name="next"/>.</summary>
    public Similarity2D Then(Similarity2D next) => new(Scale * next.Scale, Rotation + next.Rotation, next.Apply(Translation));

    /// <summary>Scales and turns about a point that stays where it is.</summary>
    public static Similarity2D About(Vector2 center, float scale, float rotation = 0)
    {
        var turn = new Similarity2D(scale, rotation, Vector2.Zero);
        return turn with { Translation = center - turn.Apply(center) };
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
    // How far a point can have moved between two frames of one stop. Trying every reference point as its partner
    // took seconds per frame at 5000 LEDs. Widen for footage that moves more.
    private const float MinPartnerPx = 50, PartnerDiagonalFraction = 0.15f;
    // ponytail: a frame that fits nowhere used to cost all 40 trials: over a million hypotheses at 5000 LEDs. Trials stop
    // once this many were scored and none reached the inlier target. Only dense frames get there: a trial scores about
    // 28 000 at 5000 LEDs, so about 9 trials are left; up to 3000 LEDs all 40 fit. Measured on 60 random frames each:
    // with up to 25 % stray blobs every frame was aligned (the most needed was 200 000), also with 30 % at 4000 LEDs;
    // at 5000 LEDs and 30 % strays, right at the inlier target, 5 of the 60 needed more and are now refused. That costs
    // the view, never a wrong id. Raise the limit (450 000 covered all of them), or pick the second point at a fixed
    // distance through a grid so that a trial costs less, if dense scans lose views.
    internal const int MaxScoredWithoutConsensus = 250_000;

    /// <summary>
    /// The similarity that maps <paramref name="moving"/> points onto <paramref name="reference"/> points,
    /// or null if no motion within 0.8–1.25x scale and ±15° rotation puts at least 70 % of the moving points
    /// (and at least 3) within <paramref name="inlierPx"/> of a reference point. No correspondences are
    /// needed and <paramref name="moving"/> may be a subset of <paramref name="reference"/> (a pattern frame
    /// shows about half the LEDs). Deterministic.
    /// <para>
    /// RANSAC on 2-point samples: a random moving pair is tried against every reference pair it could
    /// correspond to, hypotheses are scored by nearest-neighbour inliers, and the winner is refit by least
    /// squares over its inliers. A point is only tried against reference points within 50 px or 15 % of the
    /// diagonal of the reference points' bounding box (the larger of the two): hand shake moves nothing further.
    /// The work is bounded: once 250 000 hypotheses were scored without one reaching the 70 %, no further sample is
    /// drawn and the result is null. More moving points than 1 / 0.7 times the reference points can never fit and
    /// are refused at once.
    /// </para>
    /// </summary>
    public static Similarity2D? Align(IReadOnlyList<Vector2> reference, IReadOnlyList<Vector2> moving, float inlierPx = 3) =>
        Align(reference, moving, inlierPx, out _);

    /// <param name="scored">How many hypotheses had their inliers counted: the work done, whatever the machine.</param>
    internal static Similarity2D? Align(IReadOnlyList<Vector2> reference, IReadOnlyList<Vector2> moving, float inlierPx, out int scored)
    {
        scored = 0;
        var need = Math.Max(3, (int)Math.Ceiling(MinInlierFraction * moving.Count));
        if (moving.Count < need || reference.Count < need) return null;

        var grid = new PointGrid(reference);
        var rng = new Random(Seed);
        var order = Enumerable.Range(0, moving.Count).ToArray();
        rng.Shuffle(order);
        var shuffled = Array.ConvertAll(order, i => moving[i]); // the points in the order they are counted in
        List<int> near = [], partners = [];
        Vector2 min = reference[0], max = min;
        foreach (var p in reference) (min, max) = (Vector2.Min(min, p), Vector2.Max(max, p));
        var reach = Math.Max(MinPartnerPx, PartnerDiagonalFraction * Vector2.Distance(min, max));

        Fit? best = null;
        var bestCount = 0;
        var bestMotion = float.MaxValue;
        for (int trial = 0, last = Trials; trial < last; trial++)
        {
            if (bestCount >= need) last = Math.Min(last, trial + TrialsAfterSuccess);
            else if (scored >= MaxScoredWithoutConsensus) break;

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

            grid.Within(a, reach, partners);
            foreach (var partner in partners)
            {
                var a2 = reference[partner];
                grid.Within(a2 + (b - a), 0.4f * length, near); // covers the scale / rotation limits
                foreach (var j in near)
                {
                    var fit = Fit.FromTwo(a, a2, b, reference[j]);
                    if (!fit.WithinLimits) continue;
                    // On a tie the smaller motion wins: a regular LED layout also fits shifted by one pitch.
                    scored++;
                    var count = Count(fit, shuffled, grid, inlierPx, bestCount);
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
    private static int Count(Fit fit, Vector2[] shuffled, PointGrid grid, float inlierPx, int toBeat)
    {
        var count = 0;
        for (var k = 0; k < shuffled.Length; k++)
        {
            if (grid.Nearest(fit.Apply(shuffled[k]), inlierPx) >= 0) count++;
            if (count + shuffled.Length - k - 1 < toBeat) return count;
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

        /// <summary>The similarity taking <paramref name="a"/> onto <paramref name="a2"/> and <paramref name="b"/> onto
        /// <paramref name="b2"/>; a and b must differ. What <see cref="FromPairs"/> gives for the two pairs, without a list.</summary>
        public static Fit FromTwo(Vector2 a, Vector2 a2, Vector2 b, Vector2 b2)
        {
            double x = b.X - a.X, y = b.Y - a.Y, u = b2.X - a2.X, v = b2.Y - a2.Y, norm = x * x + y * y;
            double p = (x * u + y * v) / norm, q = (x * v - y * u) / norm;
            return new Fit(p, q, a2.X - (p * a.X - q * a.Y), a2.Y - (q * a.X + p * a.Y));
        }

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

/// <summary>Uniform grid over a point set for radius queries: the points of cell c are <c>_items[_start[c].._start[c + 1]]</c>.
/// Flat arrays, because alignment asks millions of times.</summary>
internal sealed class PointGrid
{
    private const float Cell = 16;
    private const int MaxCellsPerAxis = 1024; // points further out share the cells at the edge
    private readonly Vector2[] _points;
    private readonly float _x0, _y0; // cell coordinates of the first column and row
    private readonly int _nx = 1, _ny = 1;
    private readonly int[] _start, _items;

    public PointGrid(IReadOnlyList<Vector2> points)
    {
        _points = [.. points];
        if (_points.Length > 0)
        {
            Vector2 min = _points[0], max = min;
            foreach (var p in _points) (min, max) = (Vector2.Min(min, p), Vector2.Max(max, p));
            (_x0, _y0) = (MathF.Floor(min.X / Cell), MathF.Floor(min.Y / Cell));
            _nx = (int)Math.Clamp(MathF.Floor(max.X / Cell) - _x0 + 1, 1, MaxCellsPerAxis);
            _ny = (int)Math.Clamp(MathF.Floor(max.Y / Cell) - _y0 + 1, 1, MaxCellsPerAxis);
        }
        _start = new int[_nx * _ny + 1];
        _items = new int[_points.Length];
        var cellOf = new int[_points.Length];
        for (var i = 0; i < _points.Length; i++)
        {
            cellOf[i] = Row(_points[i].Y) * _nx + Column(_points[i].X);
            _start[cellOf[i] + 1]++;
        }
        for (var c = 0; c < _start.Length - 1; c++) _start[c + 1] += _start[c];
        var next = _start[..^1];
        for (var i = 0; i < _points.Length; i++) _items[next[cellOf[i]]++] = i;
    }

    // Clamped, so a point within reach of p always lies in a cell between those of p - radius and p + radius.
    private int Column(float x) => (int)Math.Clamp(MathF.Floor(x / Cell) - _x0, 0, _nx - 1);
    private int Row(float y) => (int)Math.Clamp(MathF.Floor(y / Cell) - _y0, 0, _ny - 1);

    /// <summary>Fills <paramref name="result"/> with the indices of all points within <paramref name="radius"/> of <paramref name="p"/>.</summary>
    public void Within(Vector2 p, float radius, List<int> result)
    {
        result.Clear();
        int x0 = Column(p.X - radius), x1 = Column(p.X + radius), y1 = Row(p.Y + radius);
        for (var y = Row(p.Y - radius); y <= y1; y++)
            for (int k = _start[y * _nx + x0], end = _start[y * _nx + x1 + 1]; k < end; k++)
                if (Vector2.DistanceSquared(_points[_items[k]], p) <= radius * radius)
                    result.Add(_items[k]);
    }

    /// <summary>Index of the point nearest to <paramref name="p"/> within <paramref name="radius"/>, or -1.</summary>
    public int Nearest(Vector2 p, float radius)
    {
        var best = -1;
        var bestD2 = radius * radius;
        int x0 = Column(p.X - radius), x1 = Column(p.X + radius), y1 = Row(p.Y + radius);
        for (var y = Row(p.Y - radius); y <= y1; y++)
            for (int k = _start[y * _nx + x0], end = _start[y * _nx + x1 + 1]; k < end; k++)
                if (Vector2.DistanceSquared(_points[_items[k]], p) is var d2 && d2 <= bestD2)
                    (best, bestD2) = (_items[k], d2);
        return best;
    }
}
