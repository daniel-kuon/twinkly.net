namespace LightShow.Scanning.Reconstruction;

/// <summary>Relative pose of two views from point matches: normalized 8-point + RANSAC, then cheirality.</summary>
internal static class EssentialPose
{
    private const int RansacIterations = 300;

    /// <summary>
    /// Pose of view 2 relative to view 1 (<c>x2 ∝ R·x1 + T</c>, |T| = 1), the matches consistent with it,
    /// and the median triangulation angle of those matches.
    /// </summary>
    public sealed record Result(double[] R, V3 T, bool[] Inliers, double MedianParallaxDeg);

    /// <param name="p1">Matches in view 1 in focal-normalized coordinates (centered pixel / focal).</param>
    /// <param name="p2">The same points in view 2.</param>
    /// <param name="threshold">Inlier bound on the Sampson distance, in the same normalized units.</param>
    /// <param name="seed">RANSAC seed (deterministic).</param>
    public static Result? Estimate((double X, double Y)[] p1, (double X, double Y)[] p2, double threshold, int seed)
    {
        var n = p1.Length;
        if (n < 8) return null;
        var rng = new Random(seed);
        var order = Enumerable.Range(0, n).ToArray();
        bool[]? best = null;
        var bestCount = 0;
        for (var iter = 0; iter < RansacIterations; iter++)
        {
            for (var i = 0; i < 8; i++) // partial Fisher–Yates: 8 distinct indices
            {
                var j = rng.Next(i, n);
                (order[i], order[j]) = (order[j], order[i]);
            }
            if (Fit(p1, p2, order.AsSpan(0, 8)) is not { } e) continue;
            var inliers = Inliers(e, p1, p2, threshold, out var count);
            if (count > bestCount) (best, bestCount) = (inliers, count);
        }
        if (best is null || bestCount < 8) return null;

        // Refit on all inliers, twice, so the consensus set settles.
        for (var pass = 0; pass < 2; pass++)
        {
            var idx = Enumerable.Range(0, n).Where(i => best[i]).ToArray();
            if (Fit(p1, p2, idx) is not { } e) return null;
            best = Inliers(e, p1, p2, threshold, out bestCount);
            if (bestCount < 8) return null;
            if (pass == 1) return Decompose(e, p1, p2, best);
        }
        return null;
    }

    /// <summary>Normalized 8-point estimate with rank 2 enforced; null for degenerate samples.</summary>
    private static double[]? Fit((double X, double Y)[] p1, (double X, double Y)[] p2, ReadOnlySpan<int> idx)
    {
        if (Hartley(p1, idx) is not { } n1 || Hartley(p2, idx) is not { } n2) return null;
        var rows = new List<double[]>(idx.Length);
        foreach (var i in idx)
        {
            double x1 = (p1[i].X - n1.Cx) * n1.S, y1 = (p1[i].Y - n1.Cy) * n1.S;
            double x2 = (p2[i].X - n2.Cx) * n2.S, y2 = (p2[i].Y - n2.Cy) * n2.S;
            rows.Add([x2 * x1, x2 * y1, x2, y2 * x1, y2 * y1, y2, x1, y1, 1]);
        }
        var e = Linear.NullVector(rows, 9);

        var svd = M3.ToMathNet(e).Svd();
        var s = svd.S.Clone();
        s[2] = 0;
        var rank2 = M3.FromMathNet(svd.U * MathNet.Numerics.LinearAlgebra.Matrix<double>.Build.DenseOfDiagonalVector(s) * svd.VT);

        // Undo the normalization: E = T2ᵀ · En · T1 with T = [s 0 −s·cx; 0 s −s·cy; 0 0 1].
        double[] t1 = [n1.S, 0, -n1.S * n1.Cx, 0, n1.S, -n1.S * n1.Cy, 0, 0, 1];
        double[] t2 = [n2.S, 0, -n2.S * n2.Cx, 0, n2.S, -n2.S * n2.Cy, 0, 0, 1];
        var result = M3.Mul(M3.Transpose(t2), M3.Mul(rank2, t1));
        foreach (var v in result)
            if (!double.IsFinite(v)) return null;
        return result;
    }

    /// <summary>Centroid and scale bringing the points to mean distance √2 from the origin.</summary>
    private static (double Cx, double Cy, double S)? Hartley((double X, double Y)[] p, ReadOnlySpan<int> idx)
    {
        double cx = 0, cy = 0, dist = 0;
        foreach (var i in idx)
        {
            cx += p[i].X;
            cy += p[i].Y;
        }
        cx /= idx.Length;
        cy /= idx.Length;
        foreach (var i in idx) dist += Math.Sqrt((p[i].X - cx) * (p[i].X - cx) + (p[i].Y - cy) * (p[i].Y - cy));
        dist /= idx.Length;
        return dist > 1e-12 ? (cx, cy, Math.Sqrt(2) / dist) : null;
    }

    private static bool[] Inliers(double[] e, (double X, double Y)[] p1, (double X, double Y)[] p2, double threshold, out int count)
    {
        var inliers = new bool[p1.Length];
        count = 0;
        for (var i = 0; i < p1.Length; i++)
        {
            V3 x1 = new(p1[i].X, p1[i].Y, 1), x2 = new(p2[i].X, p2[i].Y, 1);
            V3 l2 = M3.Apply(e, x1), l1 = M3.ApplyT(e, x2);
            var num = x2.Dot(l2);
            var sampson = num * num / (l2.X * l2.X + l2.Y * l2.Y + l1.X * l1.X + l1.Y * l1.Y);
            if (!(sampson < threshold * threshold)) continue; // NaN counts as outlier
            inliers[i] = true;
            count++;
        }
        return inliers;
    }

    /// <summary>Picks, of the four (R, ±t) factorizations, the one with the most points in front of both cameras.</summary>
    private static Result? Decompose(double[] e, (double X, double Y)[] p1, (double X, double Y)[] p2, bool[] inliers)
    {
        var svd = M3.ToMathNet(e).Svd();
        var u = svd.U;
        var vt = svd.VT;
        if (u.Determinant() < 0) u = -u;
        if (vt.Determinant() < 0) vt = -vt;
        var w = M3.ToMathNet([0, -1, 0, 1, 0, 0, 0, 0, 1]);
        var t = new V3(u[0, 2], u[1, 2], u[2, 2]);
        var total = inliers.Count(b => b);

        Result? best = null;
        var bestCount = 0;
        foreach (var r in new[] { M3.FromMathNet(u * w * vt), M3.FromMathNet(u * w.Transpose() * vt) })
            foreach (var tt in new[] { t, -t })
            {
                // View 1 is the world frame; view 2 has world-from-camera rotation Rᵀ and center −Rᵀ·t.
                var c2 = -M3.ApplyT(r, tt);
                var angles = new List<double>();
                var front = new bool[inliers.Length];
                for (var i = 0; i < inliers.Length; i++)
                {
                    if (!inliers[i]) continue;
                    var d1 = new V3(p1[i].X, p1[i].Y, 1).Normalized;
                    var d2 = M3.ApplyT(r, new V3(p2[i].X, p2[i].Y, 1).Normalized);
                    if (!Triangulation.TryTriangulate([(default, d1), (c2, d2)], out _, out var angle)) continue;
                    front[i] = true;
                    angles.Add(angle);
                }
                if (angles.Count <= bestCount) continue;
                angles.Sort();
                bestCount = angles.Count;
                best = new Result(r, tt, front, angles[angles.Count / 2]);
            }
        // A real two-view geometry puts (nearly) all consistent matches in front of both cameras.
        return best is not null && bestCount >= 8 && bestCount >= 0.75 * total ? best : null;
    }
}
