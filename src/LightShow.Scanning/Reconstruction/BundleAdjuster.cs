using MathNet.Numerics.LinearAlgebra;

namespace LightShow.Scanning.Reconstruction;

/// <summary>
/// Levenberg–Marquardt on the Huber-robustified reprojection error. Camera poses (6 each), the shared
/// log-focal and k1 form the "camera" block; points (3 each) are eliminated with the Schur complement,
/// so each iteration solves one small dense system.
/// </summary>
internal static class BundleAdjuster
{
    /// <summary>Residuals beyond this many pixels are down-weighted (linear instead of quadratic cost).</summary>
    private const double HuberPx = 3;
    private const double BehindCameraCost = 1e6;

    private sealed record State(Cam?[] Cams, V3[] Points, double F, double K1);

    private readonly record struct Ob(int Cam, int Point, double U, double V);

    /// <summary>
    /// Refines <paramref name="scene"/> in place. Cameras not in <paramref name="freeCams"/> stay fixed
    /// (fix one to pin the gauge; the remaining scale freedom is absorbed by the damping).
    /// With <paramref name="points"/> false the points are fixed and only observations of free cameras
    /// count (pose refinement / PnP).
    /// </summary>
    public static void Run(Scene scene, IReadOnlyCollection<int> freeCams, bool points, bool focal, bool k1, int maxIterations)
    {
        var camOffset = new int[scene.Cams.Length];
        Array.Fill(camOffset, -1);
        var nc = 0;
        foreach (var c in freeCams)
        {
            camOffset[c] = nc;
            nc += 6;
        }
        var focalIdx = focal ? nc++ : -1;
        var k1Idx = k1 ? nc++ : -1;
        if (nc == 0 && !points) return;

        var ids = scene.Points.Keys.ToArray();
        var pointIndex = new Dictionary<int, int>(ids.Length);
        for (var i = 0; i < ids.Length; i++) pointIndex[ids[i]] = i;

        var obs = new List<Ob>();
        var active = new SortedSet<int>[ids.Length]; // camera-block parameters each point couples with
        for (var c = 0; c < scene.Cams.Length; c++)
        {
            if (scene.Cams[c] is null || (!points && camOffset[c] < 0)) continue;
            foreach (var (id, (u, v)) in scene.Obs[c])
            {
                if (!pointIndex.TryGetValue(id, out var j)) continue;
                obs.Add(new Ob(c, j, u, v));
                var set = active[j] ??= [];
                for (var k = 0; k < 6 && camOffset[c] >= 0; k++) set.Add(camOffset[c] + k);
                if (focalIdx >= 0) set.Add(focalIdx);
                if (k1Idx >= 0) set.Add(k1Idx);
            }
        }
        if (obs.Count == 0) return;
        var activeIdx = active.Select(s => s?.ToArray() ?? []).ToArray();

        var state = new State((Cam?[])scene.Cams.Clone(), ids.Select(id => scene.Points[id]).ToArray(), scene.F, scene.K1);
        var cost = Cost(state, obs);
        var lambda = 1e-3;

        var u2 = new double[nc, nc];
        var gc = new double[nc];
        var vBlocks = new double[ids.Length][];
        var gp = new V3[ids.Length];
        var wBlocks = new double[ids.Length][]; // nc × 3, row-major
        for (var j = 0; j < ids.Length && points; j++)
        {
            vBlocks[j] = new double[9];
            wBlocks[j] = new double[nc * 3];
        }
        Span<int> idx = stackalloc int[8];
        Span<double> jc = stackalloc double[16]; // 2 × 8: d(u,v) / d(camera-block params of this observation)
        Span<double> jp = stackalloc double[6];  // 2 × 3: d(u,v) / d(point)

        for (var iter = 0; iter < maxIterations; iter++)
        {
            // --- Normal equations ---
            Array.Clear(u2);
            Array.Clear(gc);
            for (var j = 0; j < ids.Length && points; j++)
            {
                Array.Clear(vBlocks[j]);
                Array.Clear(wBlocks[j]);
                gp[j] = default;
            }
            foreach (var ob in obs)
            {
                if (!Residual(state.Cams[ob.Cam]!, state.F, state.K1, state.Points[ob.Point], ob.U, ob.V,
                        out var rx, out var ry, jc, jp)) continue;
                var norm = Math.Sqrt(rx * rx + ry * ry);
                var w = norm <= HuberPx ? 1 : HuberPx / norm;

                // Gather this observation's camera-block columns: [6 pose | focal | k1] → global indices.
                var n = 0;
                for (var k = 0; k < 6 && camOffset[ob.Cam] >= 0; k++)
                {
                    idx[n] = camOffset[ob.Cam] + k;
                    jc[n] = jc[k];
                    jc[8 + n++] = jc[8 + k];
                }
                if (focalIdx >= 0)
                {
                    idx[n] = focalIdx;
                    jc[n] = jc[6];
                    jc[8 + n++] = jc[14];
                }
                if (k1Idx >= 0)
                {
                    idx[n] = k1Idx;
                    jc[n] = jc[7];
                    jc[8 + n++] = jc[15];
                }

                for (var a = 0; a < n; a++)
                {
                    gc[idx[a]] += w * (jc[a] * rx + jc[8 + a] * ry);
                    for (var b = 0; b < n; b++) u2[idx[a], idx[b]] += w * (jc[a] * jc[b] + jc[8 + a] * jc[8 + b]);
                }
                if (!points) continue;
                var vb = vBlocks[ob.Point];
                var wb = wBlocks[ob.Point];
                for (var a = 0; a < 3; a++)
                {
                    for (var b = 0; b < 3; b++) vb[3 * a + b] += w * (jp[a] * jp[b] + jp[3 + a] * jp[3 + b]);
                    for (var b = 0; b < n; b++) wb[3 * idx[b] + a] += w * (jc[b] * jp[a] + jc[8 + b] * jp[3 + a]);
                }
                gp[ob.Point] += new V3(jp[0] * rx + jp[3] * ry, jp[1] * rx + jp[4] * ry, jp[2] * rx + jp[5] * ry) * w;
            }

            // --- Damped solve; raise lambda until the cost drops ---
            var improved = false;
            for (var attempt = 0; attempt < 10 && !improved; attempt++, lambda *= 5)
            {
                var s = Matrix<double>.Build.Dense(nc, nc, (i, j) => u2[i, j]);
                var rhs = Vector<double>.Build.Dense(nc, i => -gc[i]);
                for (var i = 0; i < nc; i++) s[i, i] += lambda * u2[i, i] + 1e-12;

                var vInv = new double[ids.Length][];
                for (var j = 0; j < ids.Length && points; j++)
                {
                    var vd = (double[])vBlocks[j].Clone();
                    for (var k = 0; k < 9; k += 4) vd[k] *= 1 + lambda;
                    if (M3.Inverse(vd) is not { } inv) continue; // unobserved this iteration: leave the point alone
                    vInv[j] = inv;
                    var wb = wBlocks[j];
                    var g = gp[j];
                    foreach (var a in activeIdx[j])
                    {
                        // t = row a of W·V⁻¹
                        double t0 = wb[3 * a] * inv[0] + wb[3 * a + 1] * inv[3] + wb[3 * a + 2] * inv[6];
                        double t1 = wb[3 * a] * inv[1] + wb[3 * a + 1] * inv[4] + wb[3 * a + 2] * inv[7];
                        double t2 = wb[3 * a] * inv[2] + wb[3 * a + 1] * inv[5] + wb[3 * a + 2] * inv[8];
                        rhs[a] += t0 * g.X + t1 * g.Y + t2 * g.Z;
                        foreach (var b in activeIdx[j])
                            s[a, b] -= t0 * wb[3 * b] + t1 * wb[3 * b + 1] + t2 * wb[3 * b + 2];
                    }
                }

                double[] dc;
                try
                {
                    dc = nc > 0 ? s.Solve(rhs).ToArray() : [];
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    continue; // singular / non-convergent solve: same as a rejected step, retry with more damping
                }
                if (dc.Any(d => !double.IsFinite(d))) continue;

                var trial = Apply(state, dc, camOffset, focalIdx, k1Idx, scene.FMin, scene.FMax);
                for (var j = 0; j < ids.Length && points; j++)
                {
                    if (vInv[j] is not { } inv) continue;
                    var wb = wBlocks[j];
                    var r = gp[j];
                    foreach (var a in activeIdx[j])
                        r += new V3(wb[3 * a], wb[3 * a + 1], wb[3 * a + 2]) * dc[a];
                    trial.Points[j] = state.Points[j] - M3.Apply(inv, r);
                }

                var trialCost = Cost(trial, obs);
                if (!(trialCost < cost)) continue;
                improved = true;
                var gain = (cost - trialCost) / cost;
                state = trial;
                cost = trialCost;
                lambda = Math.Max(lambda / 50, 1e-10); // net /10 after the loop increment
                if (gain < 1e-7) iter = maxIterations;
            }
            if (!improved) break;
        }

        for (var c = 0; c < scene.Cams.Length; c++) scene.Cams[c] = state.Cams[c];
        for (var j = 0; j < ids.Length; j++) scene.Points[ids[j]] = state.Points[j];
        scene.F = state.F;
        scene.K1 = state.K1;
    }

    private static State Apply(State s, double[] dc, int[] camOffset, int focalIdx, int k1Idx, double fMin, double fMax)
    {
        var cams = (Cam?[])s.Cams.Clone();
        for (var c = 0; c < cams.Length; c++)
        {
            var o = camOffset[c];
            if (o < 0 || cams[c] is not { } cam) continue;
            cams[c] = new Cam(M3.Mul(cam.R, M3.Exp(new V3(dc[o], dc[o + 1], dc[o + 2]))), cam.C + new V3(dc[o + 3], dc[o + 4], dc[o + 5]));
        }
        return new State(cams, (V3[])s.Points.Clone(),
            focalIdx >= 0 ? Math.Clamp(s.F * Math.Exp(Math.Clamp(dc[focalIdx], -0.5, 0.5)), fMin, fMax) : s.F,
            k1Idx >= 0 ? Math.Clamp(s.K1 + dc[k1Idx], -Scene.K1Limit, Scene.K1Limit) : s.K1);
    }

    private static double Cost(State s, List<Ob> obs)
    {
        Span<double> none = default;
        double cost = 0;
        foreach (var ob in obs)
        {
            if (!Residual(s.Cams[ob.Cam]!, s.F, s.K1, s.Points[ob.Point], ob.U, ob.V, out var rx, out var ry, none, none))
            {
                cost += BehindCameraCost;
                continue;
            }
            var r2 = rx * rx + ry * ry;
            cost += r2 <= HuberPx * HuberPx ? r2 : 2 * HuberPx * Math.Sqrt(r2) - HuberPx * HuberPx;
        }
        return double.IsNaN(cost) ? double.PositiveInfinity : cost;
    }

    /// <summary>
    /// Reprojection residual and, when the spans are non-empty, its Jacobians. <paramref name="jc"/> is
    /// 2×8 (rows at 0 and 8): rotation (R ← R·Exp(ω)), center, log-focal, k1. <paramref name="jp"/> is 2×3.
    /// False when the point is not in front of the camera.
    /// </summary>
    private static bool Residual(Cam cam, double f, double k1, V3 world, double u, double v,
        out double rx, out double ry, Span<double> jc, Span<double> jp)
    {
        rx = ry = 0;
        var p = cam.ToCamera(world);
        if (!(p.Z > 1e-9)) return false;
        double iz = 1 / p.Z, x = p.X * iz, y = p.Y * iz, r2 = x * x + y * y, g = 1 + k1 * r2;
        double pu = f * g * x, pv = f * g * y;
        rx = pu - u;
        ry = pv - v;
        if (jc.IsEmpty) return true;

        // d(u,v)/d(x,y), then d(u,v)/dp with d(x,y)/dp = [1/z 0 −x/z; 0 1/z −y/z].
        double a00 = f * (g + 2 * k1 * x * x), a01 = f * 2 * k1 * x * y, a11 = f * (g + 2 * k1 * y * y);
        double d00 = a00 * iz, d01 = a01 * iz, d02 = -(a00 * x + a01 * y) * iz;
        double d10 = a01 * iz, d11 = a11 * iz, d12 = -(a01 * x + a11 * y) * iz;

        // p = Rᵀ(X − C): dp/dX = Rᵀ, dp/dC = −Rᵀ, dp/dω = [p]× (from R ← R·Exp(ω)).
        var r = cam.R;
        for (var k = 0; k < 3; k++)
        {
            jp[k] = d00 * r[k * 3] + d01 * r[k * 3 + 1] + d02 * r[k * 3 + 2];
            jp[3 + k] = d10 * r[k * 3] + d11 * r[k * 3 + 1] + d12 * r[k * 3 + 2];
            jc[3 + k] = -jp[k];
            jc[8 + 3 + k] = -jp[3 + k];
        }
        jc[0] = d01 * p.Z - d02 * p.Y;
        jc[1] = d02 * p.X - d00 * p.Z;
        jc[2] = d00 * p.Y - d01 * p.X;
        jc[8] = d11 * p.Z - d12 * p.Y;
        jc[9] = d12 * p.X - d10 * p.Z;
        jc[10] = d10 * p.Y - d11 * p.X;
        jc[6] = pu;
        jc[14] = pv;
        jc[7] = f * r2 * x;
        jc[15] = f * r2 * y;
        return true;
    }
}
