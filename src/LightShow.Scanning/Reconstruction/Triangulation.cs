namespace LightShow.Scanning.Reconstruction;

internal static class Triangulation
{
    /// <summary>
    /// Linear N-view triangulation: the point closest (least squares) to all viewing rays, i.e. the
    /// solution of Σ(I − d·dᵀ)·X = Σ(I − d·dᵀ)·C. Fails for (near-)parallel rays, non-finite input, or
    /// when the point ends up behind any camera. <paramref name="maxAngleDeg"/> is the largest angle
    /// between two rays at the point.
    /// </summary>
    // ponytail: ray-midpoint instead of homogeneous DLT (3×3 solve, no SVD, no points at infinity);
    // it only seeds bundle adjustment, which minimizes the true reprojection error.
    public static bool TryTriangulate(IReadOnlyList<(V3 Center, V3 Dir)> rays, out V3 point, out double maxAngleDeg)
    {
        point = default;
        maxAngleDeg = 0;
        if (rays.Count < 2) return false;
        var a = new double[9];
        double bx = 0, by = 0, bz = 0;
        foreach (var (c, d) in rays)
        {
            double[] m =
            [
                1 - d.X * d.X, -d.X * d.Y, -d.X * d.Z,
                -d.Y * d.X, 1 - d.Y * d.Y, -d.Y * d.Z,
                -d.Z * d.X, -d.Z * d.Y, 1 - d.Z * d.Z,
            ];
            for (var i = 0; i < 9; i++) a[i] += m[i];
            var mc = M3.Apply(m, c);
            bx += mc.X;
            by += mc.Y;
            bz += mc.Z;
        }
        if (M3.Inverse(a) is not { } inv) return false;
        point = M3.Apply(inv, new V3(bx, by, bz));
        if (!point.IsFinite) return false;
        foreach (var (c, d) in rays)
            if (!((point - c).Dot(d) > 1e-9)) return false;
        for (var i = 0; i < rays.Count; i++)
            for (var j = i + 1; j < rays.Count; j++)
                maxAngleDeg = Math.Max(maxAngleDeg, V3.AngleDeg(point - rays[i].Center, point - rays[j].Center));
        return true;
    }
}
