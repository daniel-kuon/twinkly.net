using System.Numerics;

namespace LightShow.Scanning.Reconstruction;

/// <param name="InitialFovDegrees">Rough field of view along the longer image side; only seeds the focal-length estimate.</param>
/// <param name="TreeHeight">Real height of the lit part of the tree in meters; fixes the scale.</param>
public sealed record ReconstructionOptions(double InitialFovDegrees = 65, float TreeHeight = 2.0f);

/// <summary>
/// Camera pose of one stop in the output frame, same convention as the simulator: camera axes +X right,
/// +Y down, +Z forward; <see cref="Rotation"/> is world-from-camera, <see cref="Position"/> the camera center.
/// </summary>
public sealed record CameraPose(Quaternion Rotation, Vector3 Position);

/// <param name="Position">Meters, +Y up, origin at the tree base center.</param>
/// <param name="Observations">Number of posed stops that saw the LED.</param>
/// <param name="ResidualPx">RMS reprojection error of the LED over those stops.</param>
/// <param name="MaxTriangulationAngleDeg">Largest angle between two viewing rays at the LED; small = poorly constrained depth.</param>
public sealed record PointEstimate(Vector3 Position, int Observations, double ResidualPx, double MaxTriangulationAngleDeg);

/// <param name="Success">False when no reconstruction was possible; then <paramref name="Error"/> says why and <paramref name="Points"/> is empty.</param>
/// <param name="Error">Human-readable reason for failure, else null.</param>
/// <param name="Points">Estimate per LED id. LEDs without an estimate (seen by fewer than two posed stops) are absent.</param>
/// <param name="Cameras">One entry per input stop; null = stop dropped (too few shared LEDs or no consistent pose).</param>
/// <param name="FocalPixels">Estimated shared focal length in pixels.</param>
/// <param name="RmsReprojectionError">RMS reprojection error over all used observations, in pixels.</param>
public sealed record ReconstructionResult(bool Success, string? Error, IReadOnlyDictionary<int, PointEstimate> Points,
    IReadOnlyList<CameraPose?> Cameras, double FocalPixels, double RmsReprojectionError)
{
    /// <summary>Estimated radial lens distortion shared by all stops: pixel = FocalPixels · (1 + K1·r²) · (x, y) with
    /// r² = x² + y² in normalized image coordinates. 0 for wall mode and when fewer than three stops were posed.</summary>
    public double K1 { get; init; }

    /// <summary>Something the user should know about a successful result (e.g. the up direction had to be guessed), else null.</summary>
    public string? Warning { get; init; }
}

/// <summary>
/// Structure from motion with known correspondences (LED ids): finds LED positions and stop poses from
/// per-stop pixel observations. Pinhole model with the principal point at the image center and one
/// focal length (and radial k1) shared by all stops.
/// <para>
/// Which way is up comes from the photos: they should be taken upright (image-down = toward the floor). If they
/// do not agree with each other (phone turned every which way), and the LEDs form something clearly longer one way
/// than the others, its long axis is used instead and the result carries a <see cref="ReconstructionResult.Warning"/>.
/// Photos that agree are believed even when the LEDs are longer sideways (a garland) or narrower at the bottom: the
/// result then only carries a warning.
/// </para>
/// </summary>
public static class Reconstructor
{
    private const double MinPairParallaxDeg = 3;
    private const double OutlierPx = 6;
    /// <summary>Epipolar inlier bounds tried in turn: tight first, loose for a poor focal guess or lens distortion.</summary>
    private static readonly double[] EpipolarInlierPx = [3, 8];
    private const double MinNewPointAngleDeg = 2, MinPointAngleDeg = 1;
    /// <summary>The cameras' idea of "up" is warned about when it differs from the LED cloud's long axis by more than this.</summary>
    private const double MaxUpDisagreementDeg = 30;

    /// <summary>Never throws for bad observations: failures come back as <c>Success == false</c> with an <c>Error</c>.</summary>
    public static ReconstructionResult Solve(IReadOnlyList<StopObservations> stops, ReconstructionOptions o)
    {
        ArgumentNullException.ThrowIfNull(stops);
        ArgumentNullException.ThrowIfNull(o);
        try
        {
            return SolveCore(stops, o);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Safety net for numerical breakdowns inside the linear algebra (e.g. a decomposition that does not converge).
            return Fail(stops.Count, $"Reconstruction failed: {e.Message}");
        }
    }

    /// <summary>
    /// Flat (wall / window) layout from a single stop: image coordinates mapped to the plane z = 0 with
    /// x right, y up, scaled so the LED bounding box is <paramref name="wallWidth"/> wide, origin at its bottom center.
    /// There is no camera model in the result (<see cref="ReconstructionResult.FocalPixels"/> and
    /// <see cref="ReconstructionResult.K1"/> are 0, no camera pose), so <see cref="Verifier.Verify"/> cannot check a wall layout.
    /// </summary>
    public static ReconstructionResult Solve2D(StopObservations stop, float wallWidth)
    {
        ArgumentNullException.ThrowIfNull(stop);
        var obs = stop.ById.Where(kv => float.IsFinite(kv.Value.Pixel.X + kv.Value.Pixel.Y)).ToArray();
        if (obs.Length == 0) return Fail(1, "The stop has no LED observations.");
        float minU = obs.Min(kv => kv.Value.Pixel.X), maxU = obs.Max(kv => kv.Value.Pixel.X), maxV = obs.Max(kv => kv.Value.Pixel.Y);
        var scale = wallWidth / (maxU - minU);
        if (!(wallWidth > 0) || !float.IsFinite(scale)) return Fail(1, "The LEDs have no horizontal extent to scale to the wall width.");
        var points = obs.ToDictionary(kv => kv.Key, kv => new PointEstimate(
            new Vector3((kv.Value.Pixel.X - (minU + maxU) / 2) * scale, (maxV - kv.Value.Pixel.Y) * scale, 0), 1, 0, 0));
        return new ReconstructionResult(true, null, points, [null], 0, 0);
    }

    private static ReconstructionResult Fail(int stops, string error) =>
        new(false, error, new Dictionary<int, PointEstimate>(), new CameraPose?[stops], 0, 0);

    private static ReconstructionResult SolveCore(IReadOnlyList<StopObservations> stops, ReconstructionOptions o)
    {
        var n = stops.Count;
        if (n < 2) return Fail(n, "At least two stops are needed.");
        if (!(o.InitialFovDegrees is > 1 and < 179) || !(o.TreeHeight > 0)) return Fail(n, "Invalid options: field of view or tree height out of range.");
        var size = Math.Max(stops[0].Width, stops[0].Height);
        if (size <= 0) return Fail(n, "Invalid image size.");

        // Pixels relative to the principal point; focal from the field-of-view guess.
        var obs = stops.Select(s => s.ById
            .Where(kv => float.IsFinite(kv.Value.Pixel.X + kv.Value.Pixel.Y))
            .ToDictionary(kv => kv.Key, kv => (U: kv.Value.Pixel.X - s.Width / 2.0, V: kv.Value.Pixel.Y - s.Height / 2.0))).ToArray();
        var scene = new Scene(obs, size / 2.0 / Math.Tan(o.InitialFovDegrees * Math.PI / 360));

        // --- Initial pair: most shared LEDs with enough parallax ---
        var pairs = from a in Enumerable.Range(0, n)
                    from b in Enumerable.Range(a + 1, n - a - 1)
                    let shared = obs[a].Keys.Where(obs[b].ContainsKey).Order().ToArray()
                    where shared.Length >= Pnp.MinPoints
                    orderby shared.Length descending
                    select (a, b, shared);
        int[] Posed() => Enumerable.Range(0, n).Where(c => scene.Cams[c] is not null).ToArray();
        var first = -1;
        // The first camera stays fixed (gauge); a shared focal is only observable from three views on.
        void Adjust(int iterations, bool k1 = false)
        {
            var posed = Posed();
            BundleAdjuster.Run(scene, posed.Where(c => c != first).ToArray(), points: true, focal: posed.Length >= 3, k1: k1 && posed.Length >= 3, iterations);
        }

        foreach (var (inlierPx, (a, b, shared)) in from px in EpipolarInlierPx from pair in pairs select (px, pair))
        {
            var p1 = shared.Select(id => (obs[a][id].U / scene.F, obs[a][id].V / scene.F)).ToArray();
            var p2 = shared.Select(id => (obs[b][id].U / scene.F, obs[b][id].V / scene.F)).ToArray();
            if (EssentialPose.Estimate(p1, p2, inlierPx / scene.F, seed: 1 + a * n + b) is not { } pose
                || !(pose.MedianParallaxDeg > MinPairParallaxDeg)) continue;
            // Stop a defines the working frame; x_b = R·x_a + T.
            scene.Cams[a] = new Cam(M3.Identity, default);
            scene.Cams[b] = new Cam(M3.Transpose(pose.R), -M3.ApplyT(pose.R, pose.T));
            first = a;
            Triangulate(scene, strict: true);
            if (scene.Points.Count >= Pnp.MinPoints)
            {
                Adjust(15);
                if (MedianAngleDeg(scene) > MinPairParallaxDeg) break;
            }
            // Not a usable two-view geometry after all (e.g. noise fitted as parallax): try the next pair.
            scene.Cams[a] = scene.Cams[b] = null;
            scene.Points.Clear();
            first = -1;
        }
        if (first < 0)
            return Fail(n, $"No two stops share at least {Pnp.MinPoints} LEDs with more than {MinPairParallaxDeg}° of parallax. Move further around the tree between stops.");

        // --- Grow: pose the stop that sees the most triangulated LEDs, triangulate what it adds, refine ---
        var failed = new HashSet<int>();
        while (true)
        {
            var (next, count) = Enumerable.Range(0, n)
                .Where(c => scene.Cams[c] is null && !failed.Contains(c))
                .Select(c => (c, obs[c].Keys.Count(scene.Points.ContainsKey)))
                .OrderByDescending(t => t.Item2).FirstOrDefault((-1, 0));
            if (count < Pnp.MinPoints) break;
            if (!Pnp.TryAddStop(scene, next))
            {
                failed.Add(next);
                continue;
            }
            failed.Clear(); // new points may make a previously failed stop solvable
            Triangulate(scene, strict: true);
            Adjust(10);
        }

        // --- Final: everything seen by two or more posed stops, full bundle adjustment ---
        Triangulate(scene, strict: false);
        Adjust(60);
        PruneOutliers(scene);
        Adjust(30, k1: true);

        if (scene.IntrinsicsAtBound)
            return Fail(n, "The camera intrinsics did not converge (focal length or lens distortion ran into its limit). Check the field-of-view setting and rescan.");
        return BuildResult(scene, o.TreeHeight);
    }

    /// <summary>
    /// Adds every not yet triangulated LED seen by at least two posed stops. Strict mode (while the
    /// structure is still growing) also demands a wide triangulation angle and agreement of all views.
    /// </summary>
    private static void Triangulate(Scene scene, bool strict)
    {
        var views = new Dictionary<int, List<int>>();
        for (var c = 0; c < scene.Cams.Length; c++)
        {
            if (scene.Cams[c] is null) continue;
            foreach (var id in scene.Obs[c].Keys)
            {
                if (scene.Points.ContainsKey(id)) continue;
                if (!views.TryGetValue(id, out var list)) views[id] = list = [];
                list.Add(c);
            }
        }
        foreach (var (id, stops) in views)
        {
            var rays = stops.Select(c => (scene.Cams[c]!.C, scene.Ray(scene.Cams[c]!, scene.Obs[c][id].U, scene.Obs[c][id].V))).ToArray();
            if (!Triangulation.TryTriangulate(rays, out var point, out var angle) || angle < (strict ? MinNewPointAngleDeg : MinPointAngleDeg)) continue;
            scene.Points[id] = point;
            if (strict && stops.Any(c => !(scene.Residual(c, id) <= 0.02 * scene.F))) scene.Points.Remove(id);
        }
    }

    /// <summary>
    /// Removes observations that still disagree grossly after robust bundle adjustment (wrongly decoded
    /// ids, reflections), then points left with fewer than two views.
    /// </summary>
    private static void PruneOutliers(Scene scene)
    {
        var all = (from c in Enumerable.Range(0, scene.Cams.Length)
                   where scene.Cams[c] is not null
                   from id in scene.Obs[c].Keys
                   where scene.Points.ContainsKey(id)
                   select (c, id, Residual: scene.Residual(c, id))).ToArray();
        if (all.Length == 0) return;
        var limit = Math.Max(OutlierPx, 4 * all.Select(o => o.Residual).Order().ElementAt(all.Length / 2));
        foreach (var (c, id, residual) in all)
            if (!(residual <= limit)) scene.Obs[c].Remove(id);
        foreach (var id in scene.Points.Keys.ToArray())
            if (Enumerable.Range(0, scene.Cams.Length).Count(c => scene.Cams[c] is not null && scene.Obs[c].ContainsKey(id)) < 2)
                scene.Points.Remove(id);
    }

    /// <summary>Median over all points of the largest angle between two of its viewing rays.</summary>
    private static double MedianAngleDeg(Scene scene)
    {
        var centers = scene.Cams.Select((cam, c) => (cam, c)).Where(t => t.cam is not null).ToArray();
        var angles = scene.Points.Select(kv =>
        {
            var dirs = centers.Where(t => scene.Obs[t.c].ContainsKey(kv.Key)).Select(t => kv.Value - t.cam!.C).ToArray();
            double max = 0;
            for (var i = 0; i < dirs.Length; i++)
                for (var j = i + 1; j < dirs.Length; j++)
                    max = Math.Max(max, V3.AngleDeg(dirs[i], dirs[j]));
            return max;
        }).Order().ToArray();
        return angles.Length == 0 ? 0 : angles[angles.Length / 2];
    }

    /// <summary>
    /// The direction in which the LED cloud is longest (largest-variance axis), if it is clearly longer that way than
    /// any other (twice the variance): a squat bush has no such axis. <c>NarrowEnd</c> is +1 when the cloud gets
    /// narrower toward +Axis (the tip of a tree), else −1.
    /// </summary>
    private static (V3 Axis, int NarrowEnd)? LongAxis(V3[] points)
    {
        var mean = points.Aggregate(default(V3), (sum, p) => sum + p) * (1.0 / points.Length);
        var cov = MathNet.Numerics.LinearAlgebra.Matrix<double>.Build.Dense(3, 3);
        foreach (var p in points)
        {
            var d = p - mean;
            double[] v = [d.X, d.Y, d.Z];
            for (var i = 0; i < 3; i++)
                for (var j = 0; j < 3; j++)
                    cov[i, j] += v[i] * v[j];
        }
        var evd = cov.Evd(MathNet.Numerics.LinearAlgebra.Symmetricity.Symmetric); // eigenvalues ascending
        if (!(evd.EigenValues[2].Real > 2 * evd.EigenValues[1].Real)) return null;
        var e = evd.EigenVectors.Column(2);
        var axis = new V3(e[0], e[1], e[2]).Normalized;
        if (!axis.IsFinite) return null;

        // Mean distance from the axis, below and above the middle.
        double low = 0, high = 0;
        int lowCount = 0, highCount = 0;
        foreach (var p in points)
        {
            var d = p - mean;
            var along = d.Dot(axis);
            var off = (d - axis * along).Length;
            if (along < 0) { low += off; lowCount++; }
            else { high += off; highCount++; }
        }
        return (axis, low / Math.Max(lowCount, 1) >= high / Math.Max(highCount, 1) ? 1 : -1);
    }

    private static ReconstructionResult BuildResult(Scene scene, float treeHeight)
    {
        var n = scene.Cams.Length;
        var posed = Enumerable.Range(0, n).Where(c => scene.Cams[c] is not null).ToArray();

        // Per-point statistics in the working frame.
        var stats = new Dictionary<int, (V3 P, int Count, double Residual, double Angle)>();
        double sumSquares = 0;
        var residualCount = 0;
        foreach (var (id, p) in scene.Points)
        {
            var stops = posed.Where(c => scene.Obs[c].ContainsKey(id)).ToArray();
            var squares = stops.Sum(c => scene.Residual(c, id) * scene.Residual(c, id));
            double angle = 0;
            for (var i = 0; i < stops.Length; i++)
                for (var j = i + 1; j < stops.Length; j++)
                    angle = Math.Max(angle, V3.AngleDeg(p - scene.Cams[stops[i]]!.C, p - scene.Cams[stops[j]]!.C));
            if (stops.Length < 2 || !p.IsFinite || !double.IsFinite(squares + angle)) continue;
            stats[id] = (p, stops.Length, Math.Sqrt(squares / stops.Length), angle);
            sumSquares += squares;
            residualCount += stops.Length;
        }
        if (stats.Count < Pnp.MinPoints) return Fail(n, "Too few LEDs could be reconstructed.");
        if (!(MedianAngleDeg(scene) > MinPairParallaxDeg))
            return Fail(n, $"The stops are too close together (less than {MinPairParallaxDeg}° of parallax). Move further around the tree between stops.");

        // Well-constrained points only, so one stray LED cannot skew axis, origin and scale.
        var residuals = stats.Values.Select(s => s.Residual).Order().ToArray();
        var maxResidual = Math.Max(2, 3 * residuals[residuals.Length / 2]);
        var solid = stats.Values.Where(s => s.Angle >= MinNewPointAngleDeg && s.Residual <= maxResidual).Select(s => s.P).ToArray();
        if (solid.Length < Pnp.MinPoints) solid = stats.Values.Select(s => s.P).ToArray();

        // Up = opposite of the average image-down direction of the cameras (people hold phones upright) …
        var down = posed.Aggregate(default(V3), (sum, c) => sum + new V3(scene.Cams[c]!.R[1], scene.Cams[c]!.R[4], scene.Cams[c]!.R[7]));
        if (!(down.Length > 1e-9)) return Fail(n, "Cannot determine the up direction from the camera orientations.");
        var up = -down.Normalized;
        var camerasAgree = down.Length / posed.Length > 0.5; // phones turned sideways while walking around point every which way
        string? warning = null;
        // … cross-checked against the LEDs themselves: a tree is taller than wide, so its long axis is the vertical.
        if (LongAxis(solid) is { } tree)
        {
            var along = up.Dot(tree.Axis);
            if (!camerasAgree)
            {
                // The cameras say nothing clear, so the narrow end (the tip of a tree) is taken as the top.
                up = tree.Axis * tree.NarrowEnd;
                warning = "The photos do not look upright (phone held sideways?), so the tree's long axis was taken as vertical. " +
                          "Check that the tree is not lying down or upside down; hold the phone upright when scanning.";
            }
            // Cameras that agree are believed: a garland or a fence is longer sideways, and an icicle is narrow at the bottom.
            else if (Math.Abs(along) < Math.Cos(MaxUpDisagreementDeg * Math.PI / 180))
                warning = "The LEDs are spread out sideways rather than upward. If this is a tree, the photos were probably taken " +
                          "with the phone turned sideways: hold it upright and scan again.";
            else if (Math.Sign(along) != tree.NarrowEnd)
                warning = "The LEDs get narrower toward the bottom. If this is a tree, the photos were probably taken upside down: " +
                          "hold the phone upright and scan again.";
        }
        else if (!camerasAgree)
            warning = "The photos do not agree on which way is up, so the result may be tilted. Hold the phone upright when scanning.";

        var axis = up.Cross(new V3(0, 1, 0));
        var toYUp = axis.Length > 1e-12
            ? M3.Exp(axis.Normalized * Math.Atan2(axis.Length, up.Y))
            : up.Y > 0 ? M3.Identity : M3.Exp(new V3(Math.PI, 0, 0));

        var good = solid.Select(p => M3.Apply(toYUp, p)).ToArray();
        double minY = good.Min(p => p.Y), maxY = good.Max(p => p.Y);
        var scale = treeHeight / (maxY - minY);
        if (!double.IsFinite(scale)) return Fail(n, "The reconstructed LEDs have no vertical extent.");
        var origin = new V3(good.Average(p => p.X), minY, good.Average(p => p.Z));
        V3 ToOutput(V3 p) => (M3.Apply(toYUp, p) - origin) * scale;

        var points = stats.ToDictionary(kv => kv.Key, kv =>
            new PointEstimate(ToOutput(kv.Value.P).ToVector3(), kv.Value.Count, kv.Value.Residual, kv.Value.Angle));
        var cameras = scene.Cams.Select(c => c is null ? null : new CameraPose(M3.ToQuaternion(M3.Mul(toYUp, c.R)), ToOutput(c.C).ToVector3())).ToArray();
        var rms = Math.Sqrt(sumSquares / residualCount);

        var finite = double.IsFinite(scene.F + rms)
                     && points.Values.All(p => float.IsFinite(p.Position.X + p.Position.Y + p.Position.Z))
                     && cameras.All(c => c is null || float.IsFinite(c.Position.X + c.Position.Y + c.Position.Z + c.Rotation.X + c.Rotation.Y + c.Rotation.Z + c.Rotation.W));
        return finite
            ? new ReconstructionResult(true, null, points, cameras, scene.F, rms) { K1 = scene.K1, Warning = warning }
            : Fail(n, "Reconstruction diverged (non-finite result).");
    }
}
