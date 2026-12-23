namespace LightShow.Scanning.Reconstruction;

/// <summary>Poses a new stop against the already triangulated LEDs.</summary>
internal static class Pnp
{
    public const int MinPoints = 8;

    private const int RansacIterations = 100, SampleSize = 6;

    /// <summary>
    /// Pose from the stop's observations of known points: RANSAC over 6-point DLT samples (wrongly
    /// decoded ids are gross outliers), DLT on the consensus set, then robust LM on the reprojection
    /// error with points and intrinsics fixed. Sets <c>scene.Cams[stop]</c> and returns true on success.
    /// </summary>
    public static bool TryAddStop(Scene scene, int stop)
    {
        var ids = scene.Obs[stop].Keys.Where(scene.Points.ContainsKey).Order().ToArray();
        if (ids.Length < MinPoints) return false;
        var tolerance = Math.Max(5, 0.02 * scene.F);

        int[] Inliers(Cam cam) => ids.Where(id =>
            scene.Project(cam, scene.Points[id], out var u, out var v)
            && Math.Sqrt((u - scene.Obs[stop][id].U) * (u - scene.Obs[stop][id].U) + (v - scene.Obs[stop][id].V) * (v - scene.Obs[stop][id].V)) <= tolerance).ToArray();

        var rng = new Random(stop + 1);
        var order = (int[])ids.Clone();
        int[] best = [];
        for (var iter = 0; iter < RansacIterations && best.Length < 0.9 * ids.Length; iter++)
        {
            for (var i = 0; i < SampleSize; i++)
            {
                var j = rng.Next(i, order.Length);
                (order[i], order[j]) = (order[j], order[i]);
            }
            if (Dlt(scene, stop, order[..SampleSize]) is not { } candidate) continue;
            var inliers = Inliers(candidate);
            if (inliers.Length > best.Length) best = inliers;
        }
        if (best.Length < MinPoints || Dlt(scene, stop, best) is not { } cam) return false;

        scene.Cams[stop] = cam;
        BundleAdjuster.Run(scene, [stop], points: false, focal: false, k1: false, maxIterations: 30);
        // Accept only a pose most of the matches agree with.
        if (2 * Inliers(scene.Cams[stop]!).Length > ids.Length) return true;
        scene.Cams[stop] = null;
        return false;
    }

    private static Cam? Dlt(Scene scene, int stop, int[] ids)
    {
        // Normalize the points (centroid, mean distance 1) for conditioning.
        var centroid = ids.Aggregate(default(V3), (sum, id) => sum + scene.Points[id]) * (1.0 / ids.Length);
        var sigma = ids.Sum(id => (scene.Points[id] - centroid).Length) / ids.Length;
        if (!(sigma > 1e-12)) return null;

        var rows = new List<double[]>(2 * ids.Length);
        foreach (var id in ids)
        {
            var p = (scene.Points[id] - centroid) * (1 / sigma);
            double x = scene.Obs[stop][id].U / scene.F, y = scene.Obs[stop][id].V / scene.F;
            rows.Add([p.X, p.Y, p.Z, 1, 0, 0, 0, 0, -x * p.X, -x * p.Y, -x * p.Z, -x]);
            rows.Add([0, 0, 0, 0, p.X, p.Y, p.Z, 1, -y * p.X, -y * p.Y, -y * p.Z, -y]);
        }
        var proj = Linear.NullVector(rows, 12); // [M | m], row-major 3×4, with M ≈ scale · R(camera-from-world)

        // Fix the overall sign so the points lie in front of the camera.
        var depth = ids.Sum(id =>
        {
            var p = (scene.Points[id] - centroid) * (1 / sigma);
            return proj[8] * p.X + proj[9] * p.Y + proj[10] * p.Z + proj[11];
        });
        if (depth < 0)
            for (var i = 0; i < 12; i++) proj[i] = -proj[i];

        var svd = M3.ToMathNet([proj[0], proj[1], proj[2], proj[4], proj[5], proj[6], proj[8], proj[9], proj[10]]).Svd();
        var rcw = svd.U * svd.VT; // nearest rotation
        var scale = svd.S.Sum() / 3;
        if (!(rcw.Determinant() > 0) || !(scale > 1e-12)) return null;

        // p_cam ∝ Rcw·(X − centroid)/sigma + m/scale = Rcw·(X − C)/sigma  ⇒  C = centroid − sigma·Rcwᵀ·m/scale.
        var r = M3.Transpose(M3.FromMathNet(rcw)); // world-from-camera
        var center = centroid - M3.Apply(r, new V3(proj[3], proj[7], proj[11])) * (sigma / scale);
        return center.IsFinite ? new Cam(r, center) : null;
    }
}
