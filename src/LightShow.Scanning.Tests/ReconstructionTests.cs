using System.Numerics;
using LightShow.Scanning.Reconstruction;
using LightShow.Scanning.Simulation;
using MathNet.Numerics.LinearAlgebra;

namespace LightShow.Scanning.Tests;

public class ReconstructionTests(ITestOutputHelper output)
{
    private static readonly SyntheticTree Tree = SyntheticTree.Cone();
    private static readonly ReconstructionOptions Options = new(InitialFovDegrees: 60);

    private static List<StopObservations> RingStops(double noisePx = 0.5) =>
        SimCamera.Ring(8).Select((cam, i) => SyntheticObservations.Observe(Tree, cam, noisePx, seed: 100 + i)).ToList();

    /// <summary>Umeyama: least-squares similarity (s, R, t) with dst ≈ s·R·src + t; returns the map src → dst frame.</summary>
    private static Func<Vector3, Vector3> Similarity(Vector3[] src, Vector3[] dst)
    {
        var n = src.Length;
        var ms = src.Aggregate(Vector3.Zero, (a, b) => a + b) / n;
        var md = dst.Aggregate(Vector3.Zero, (a, b) => a + b) / n;
        var cov = Matrix<double>.Build.Dense(3, 3);
        double varSrc = 0;
        for (var i = 0; i < n; i++)
        {
            Vector3 s = src[i] - ms, d = dst[i] - md;
            varSrc += s.LengthSquared();
            double[] sv = [s.X, s.Y, s.Z], dv = [d.X, d.Y, d.Z];
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 3; c++)
                    cov[r, c] += dv[r] * sv[c];
        }
        var svd = cov.Svd();
        var sign = Matrix<double>.Build.DenseIdentity(3);
        if (svd.U.Determinant() * svd.VT.Determinant() < 0) sign[2, 2] = -1;
        var rot = svd.U * sign * svd.VT;
        var scale = (svd.S[0] + svd.S[1] + sign[2, 2] * svd.S[2]) / varSrc;
        return p =>
        {
            var v = rot * MathNet.Numerics.LinearAlgebra.Vector<double>.Build.Dense([p.X - ms.X, p.Y - ms.Y, p.Z - ms.Z]) * scale;
            return new Vector3((float)v[0], (float)v[1], (float)v[2]) + md;
        };
    }

    /// <summary>Map from the result's frame to the ground-truth frame, fitted on the LED positions.</summary>
    private static Func<Vector3, Vector3> ToTruth(ReconstructionResult r)
    {
        var ids = r.Points.Keys.Order().ToArray();
        return Similarity(ids.Select(id => r.Points[id].Position).ToArray(), ids.Select(id => Tree.Positions[id]).ToArray());
    }

    /// <summary>Observations through a lens with radial distortion k1 (same model as the reconstruction), f = 1000.</summary>
    private static StopObservations Distort(StopObservations s, double k1) => s with
    {
        ById = s.ById.ToDictionary(kv => kv.Key, kv =>
        {
            double x = (kv.Value.Pixel.X - s.Width / 2.0) / 1000, y = (kv.Value.Pixel.Y - s.Height / 2.0) / 1000, g = 1 + k1 * (x * x + y * y);
            return new Observation(new Vector2((float)(s.Width / 2.0 + 1000 * g * x), (float)(s.Height / 2.0 + 1000 * g * y)), 1f);
        }),
    };

    private static void AssertFinite(ReconstructionResult r)
    {
        Assert.True(double.IsFinite(r.FocalPixels) && double.IsFinite(r.RmsReprojectionError));
        foreach (var p in r.Points.Values)
            Assert.True(float.IsFinite(p.Position.X + p.Position.Y + p.Position.Z) && double.IsFinite(p.ResidualPx + p.MaxTriangulationAngleDeg));
        foreach (var c in r.Cameras)
            if (c is not null)
                Assert.True(float.IsFinite(c.Position.X + c.Position.Y + c.Position.Z + c.Rotation.X + c.Rotation.Y + c.Rotation.Z + c.Rotation.W));
    }

    private static double[] SortedErrors(ReconstructionResult r)
    {
        var toTruth = ToTruth(r);
        return r.Points.Select(kv => (double)Vector3.Distance(toTruth(kv.Value.Position), Tree.Positions[kv.Key])).Order().ToArray();
    }

    [Fact]
    public void Solve_RecoversTree()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stops = RingStops();
        var r = Reconstructor.Solve(stops, Options);
        sw.Stop();

        Assert.True(r.Success, r.Error);
        AssertFinite(r);
        Assert.All(r.Cameras, Assert.NotNull);
        Assert.Equal(8, r.Cameras.Count);
        // Every LED seen from at least two stops gets a position, the others none.
        var seenTwice = Enumerable.Range(0, 400).Where(id => stops.Count(s => s.ById.ContainsKey(id)) >= 2).ToArray();
        Assert.True(seenTwice.Length > 300);
        Assert.Equal(seenTwice, r.Points.Keys.Order());
        Assert.All(r.Points.Values, p => Assert.True(p.Observations >= 2 && p.MaxTriangulationAngleDeg > 1));

        var errors = SortedErrors(r);
        double median = errors[errors.Length / 2], p95 = errors[(int)(errors.Length * 0.95)];
        output.WriteLine($"points {r.Points.Count}, median {median * 100:F2} cm, p95 {p95 * 100:F2} cm, max {errors[^1] * 100:F2} cm, " +
                         $"focal {r.FocalPixels:F1}, rms {r.RmsReprojectionError:F3} px, {sw.ElapsedMilliseconds} ms");
        Assert.True(median < 0.01, $"median {median}");
        Assert.True(p95 < 0.03, $"p95 {p95}");
        Assert.InRange(r.FocalPixels, 950, 1050);
        Assert.True(sw.Elapsed.TotalSeconds < 30);
    }

    [Fact]
    public void Solve_RecoversCameraPoses()
    {
        var truth = SimCamera.Ring(8);
        var r = Reconstructor.Solve(RingStops(), Options);
        Assert.True(r.Success, r.Error);

        var toTruth = ToTruth(r);
        double worstCm = 0, worstDeg = 0;
        for (var i = 0; i < 8; i++)
        {
            var center = toTruth(r.Cameras[i]!.Position);
            var forward = Vector3.Normalize(toTruth(r.Cameras[i]!.Position + Vector3.Transform(Vector3.UnitZ, r.Cameras[i]!.Rotation)) - center);
            var toTree = Vector3.Normalize(new Vector3(0, 1, 0) - center);
            worstCm = Math.Max(worstCm, Vector3.Distance(center, truth[i].Position) * 100);
            worstDeg = Math.Max(worstDeg, Math.Acos(Math.Clamp(Vector3.Dot(forward, toTree), -1f, 1f)) * 180 / Math.PI);
            // Image-down must point down in the world too (no flipped cameras).
            Assert.True(Vector3.Normalize(toTruth(r.Cameras[i]!.Position + Vector3.Transform(Vector3.UnitY, r.Cameras[i]!.Rotation)) - center).Y < -0.9f);
        }
        output.WriteLine($"camera centers: worst {worstCm:F2} cm, forward axis: worst {worstDeg:F2} deg off the tree center");
        Assert.True(worstCm < 2, $"camera center off by {worstCm} cm");
        Assert.True(worstDeg < 2, $"forward axis off by {worstDeg} deg");
    }

    [Theory]
    [InlineData(45)] // true FOV is 65.2 deg (f = 1000 at 1280 px): focal guess 1545, 55 % too long
    [InlineData(90)] // focal guess 640, 36 % too short
    public void Solve_RecoversFromPoorFovGuess(double fovGuess)
    {
        var r = Reconstructor.Solve(RingStops(), new ReconstructionOptions(fovGuess));

        Assert.True(r.Success, r.Error);
        Assert.All(r.Cameras, Assert.NotNull);
        var errors = SortedErrors(r);
        output.WriteLine($"fov {fovGuess}: points {r.Points.Count}, median {errors[errors.Length / 2] * 100:F2} cm, p95 {errors[(int)(errors.Length * 0.95)] * 100:F2} cm, " +
                         $"focal {r.FocalPixels:F1}, rms {r.RmsReprojectionError:F3} px");
        Assert.True(errors[errors.Length / 2] < 0.01);
        Assert.True(errors[(int)(errors.Length * 0.95)] < 0.03);
        Assert.InRange(r.FocalPixels, 950, 1050);
    }

    [Theory]
    [InlineData(-0.1)] // barrel
    [InlineData(0.1)]  // pincushion
    public void Solve_HandlesRadialDistortion(double k1)
    {
        var r = Reconstructor.Solve(RingStops().Select(s => Distort(s, k1)).ToList(), Options);

        Assert.True(r.Success, r.Error);
        Assert.All(r.Cameras, Assert.NotNull);
        var errors = SortedErrors(r);
        output.WriteLine($"k1 {k1}: points {r.Points.Count}, median {errors[errors.Length / 2] * 100:F2} cm, p95 {errors[(int)(errors.Length * 0.95)] * 100:F2} cm, " +
                         $"focal {r.FocalPixels:F1}, rms {r.RmsReprojectionError:F3} px");
        Assert.True(errors[errors.Length / 2] < 0.01);
        Assert.True(errors[(int)(errors.Length * 0.95)] < 0.03);
        Assert.InRange(r.FocalPixels, 950, 1050);
        Assert.True(r.RmsReprojectionError < 1);
    }

    [Fact]
    public void Solve_UpAxisIsY()
    {
        var r = Reconstructor.Solve(RingStops(), Options);
        Assert.True(r.Success, r.Error);

        // Tree axis: line through the centroids of the bottom and top thirds of the string.
        var ids = r.Points.Keys.Order().ToArray();
        Vector3 Mean(IEnumerable<int> part) => part.Aggregate(Vector3.Zero, (a, id) => a + r.Points[id].Position) / (ids.Length / 3);
        var axis = Vector3.Normalize(Mean(ids.TakeLast(ids.Length / 3)) - Mean(ids.Take(ids.Length / 3)));
        var tiltDeg = Math.Acos(Math.Clamp(axis.Y, -1f, 1f)) * 180 / Math.PI;
        var ys = r.Points.Values.Select(p => p.Position.Y).ToArray();
        output.WriteLine($"tilt {tiltDeg:F2} deg, y range {ys.Min():F3}..{ys.Max():F3}");

        Assert.True(tiltDeg < 5, $"tilt {tiltDeg}");
        Assert.InRange(ys.Min(), -0.02f, 0.02f);
        Assert.InRange(ys.Max(), 1.95f, 2.05f);
        // Base centered on the origin, cameras standing around it at roughly chest height.
        Assert.All(r.Cameras, c => Assert.InRange(c!.Position.Y, 0.5f, 2f));
    }

    [Fact]
    public void Solve_DegenerateStops_FailsCleanly()
    {
        var rng = new Random(5);
        float J() => (float)(rng.NextDouble() * 0.02 - 0.01);
        var stops = Enumerable.Range(0, 8).Select(i => SyntheticObservations.Observe(Tree,
            SimCamera.LookAt(new Vector3(2.5f + J(), 1.2f + J(), J()), new Vector3(0, 1, 0), 1000, 1280, 720), 0.5, seed: 200 + i)).ToList();

        var r = Reconstructor.Solve(stops, Options);

        Assert.False(r.Success);
        Assert.False(string.IsNullOrWhiteSpace(r.Error));
        AssertFinite(r);
    }

    [Fact]
    public void Solve_TooFewStopsOrLeds_FailsCleanly()
    {
        var stops = RingStops();
        foreach (var r in new[]
                 {
                     Reconstructor.Solve([], Options),
                     Reconstructor.Solve([stops[0]], Options),
                     Reconstructor.Solve(stops.Select(s => s with { ById = s.ById.Take(3).ToDictionary() }).ToList(), Options),
                 })
        {
            Assert.False(r.Success);
            Assert.False(string.IsNullOrWhiteSpace(r.Error));
            AssertFinite(r);
        }
    }

    [Fact]
    public void Solve_DropsWeakStop()
    {
        var stops = RingStops();
        stops[3] = stops[3] with { ById = stops[3].ById.Take(5).ToDictionary() };

        var r = Reconstructor.Solve(stops, Options);

        Assert.True(r.Success, r.Error);
        AssertFinite(r);
        Assert.Null(r.Cameras[3]);
        Assert.Equal(7, r.Cameras.Count(c => c is not null));
        var errors = SortedErrors(r);
        output.WriteLine($"points {r.Points.Count}, median {errors[errors.Length / 2] * 100:F2} cm, p95 {errors[(int)(errors.Length * 0.95)] * 100:F2} cm");
        Assert.True(errors[errors.Length / 2] < 0.01);
        Assert.True(errors[(int)(errors.Length * 0.95)] < 0.03);
    }

    [Fact]
    public void Solve_ToleratesWronglyDecodedIds()
    {
        // 5 % of all observations land on a random pixel, as if the decoder had assigned the wrong id.
        var rng = new Random(11);
        var stops = RingStops().Select(s => s with
        {
            ById = s.ById.ToDictionary(kv => kv.Key, kv => rng.NextDouble() < 0.05
                ? new Observation(new Vector2(rng.Next(s.Width), rng.Next(s.Height)), 1f)
                : kv.Value),
        }).ToList();

        var r = Reconstructor.Solve(stops, Options);

        Assert.True(r.Success, r.Error);
        AssertFinite(r);
        Assert.All(r.Cameras, Assert.NotNull);
        var errors = SortedErrors(r);
        output.WriteLine($"points {r.Points.Count}, median {errors[errors.Length / 2] * 100:F2} cm, p95 {errors[(int)(errors.Length * 0.95)] * 100:F2} cm, " +
                         $"max {errors[^1] * 100:F2} cm, focal {r.FocalPixels:F1}, rms {r.RmsReprojectionError:F3} px");
        Assert.True(errors[errors.Length / 2] < 0.01);
        Assert.True(errors[(int)(errors.Length * 0.95)] < 0.03);
        Assert.InRange(r.FocalPixels, 950, 1050);
        Assert.True(r.RmsReprojectionError < 1, "outlier observations must not survive into the result");
    }

    [Fact]
    public void Solve_TwoStops_KeepsFocalGuess()
    {
        var stops = RingStops().Take(2).ToList();

        var r = Reconstructor.Solve(stops, Options);

        Assert.True(r.Success, r.Error);
        AssertFinite(r);
        Assert.Equal(640 / Math.Tan(Math.PI / 6), r.FocalPixels, 6); // a shared focal is not observable from two views
        var errors = SortedErrors(r);
        Assert.True(errors[errors.Length / 2] < 0.03, $"median {errors[errors.Length / 2]}");
    }

    [Fact]
    public void Solve2D_ScalesToWidth()
    {
        // 10 x 6 grid on the wall z = 0, 1.8 m x 1.0 m, seen head-on from 3 m.
        var positions = new List<Vector3>();
        for (var row = 0; row < 6; row++)
            for (var col = 0; col < 10; col++)
                positions.Add(new Vector3(-0.9f + col * 0.2f, 0.5f + row * 0.2f, 0));
        var wall = new SyntheticTree(positions.ToArray(), positions.Select(_ => -Vector3.UnitZ).ToArray());
        var cam = SimCamera.LookAt(new Vector3(0, 1, -3), new Vector3(0, 1, 0), 1000, 1280, 720);

        var r = Reconstructor.Solve2D(SyntheticObservations.Observe(wall, cam, 0, 1), wallWidth: 3f);

        Assert.True(r.Success, r.Error);
        Assert.Equal(60, r.Points.Count);
        Assert.All(r.Points.Values, p => Assert.Equal(0f, p.Position.Z));
        var xs = r.Points.Values.Select(p => p.Position.X).ToArray();
        var ys = r.Points.Values.Select(p => p.Position.Y).ToArray();
        Assert.InRange(xs.Max() - xs.Min(), 3f * 0.99f, 3f * 1.01f);
        Assert.InRange(xs.Min() + xs.Max(), -0.03f, 0.03f); // centered
        Assert.InRange(ys.Min(), -1e-4f, 1e-4f);            // bottom at y = 0
        Assert.InRange(ys.Max(), 3f / 1.8f * 0.99f, 3f / 1.8f * 1.01f); // aspect kept, y up
        // Top row of the wall (highest world y, smallest image v) must come out on top.
        Assert.True(r.Points[59].Position.Y > r.Points[0].Position.Y);
        // Camera looks along +Z, so image-right is world -X: LED 0 (x = -0.9) is on the right of the image.
        Assert.True(r.Points[0].Position.X > r.Points[9].Position.X);

        var empty = Reconstructor.Solve2D(new StopObservations(1280, 720, new Dictionary<int, Observation>(), 0), 3f);
        Assert.False(empty.Success);
        Assert.NotNull(empty.Error);
    }
}
