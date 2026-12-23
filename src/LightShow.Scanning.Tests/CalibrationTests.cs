using System.Numerics;
using LightShow.Core;
using LightShow.Scanning.Reconstruction;
using LightShow.Scanning.Simulation;

namespace LightShow.Scanning.Tests;

public class CalibrationTests(ITestOutputHelper output)
{
    private static readonly SyntheticTree Tree = SyntheticTree.Cone();
    private static readonly ReconstructionOptions Options = new(InitialFovDegrees: 60);

    /// <summary>Observations through a lens with radial distortion k1 (same model as the reconstruction).</summary>
    private static StopObservations Distort(StopObservations s, double k1, double focal) => s with
    {
        ById = s.ById.ToDictionary(kv => kv.Key, kv =>
        {
            double x = (kv.Value.Pixel.X - s.Width / 2.0) / focal, y = (kv.Value.Pixel.Y - s.Height / 2.0) / focal, g = 1 + k1 * (x * x + y * y);
            return new Observation(new Vector2((float)(s.Width / 2.0 + focal * g * x), (float)(s.Height / 2.0 + focal * g * y)), 1f);
        }),
    };

    [Theory]
    [InlineData(-0.1)]
    [InlineData(0.1)]
    public void Solve_ReportsK1(double k1)
    {
        var stops = SimCamera.Ring(8).Select((cam, i) => Distort(SyntheticObservations.Observe(Tree, cam, 0.5, seed: 100 + i), k1, 1000)).ToList();
        var r = Reconstructor.Solve(stops, Options);
        Assert.True(r.Success, r.Error);
        output.WriteLine($"k1 {k1}: estimated {r.K1:F4}");
        Assert.Equal(k1, r.K1, 0.03);
    }

    [Fact]
    public void Solve2D_HasNoK1() =>
        Assert.Equal(0, Reconstructor.Solve2D(SyntheticObservations.Observe(Tree, SimCamera.Ring(1)[0], 0, 1), 2f).K1);

    [Fact]
    public void Verify_WithK1_NoFalsePositivesAtTheCorners()
    {
        // A wall of LEDs filling a wide-angle frame, seen through a lens with k1 = 0.02: some 30 px off at the corners.
        const double focal = 500, k1 = 0.02;
        var random = new Random(3);
        var leds = Enumerable.Range(0, 300).Select(i => new Led
        {
            Ref = new LedRef("wall", i), Confidence = 1,
            Position = new Vector3(random.NextSingle() * 6.4f - 3.2f, random.NextSingle() * 3.6f - 0.7f, random.NextSingle() - 0.5f),
        }).ToList();
        var cam = SimCamera.LookAt(new Vector3(0.3f, 1.2f, -2.6f), new Vector3(0, 1.1f, 0), focal, 1280, 720);
        var ideal = new StopObservations(1280, 720, Enumerable.Range(0, leds.Count)
            .Select(i => (i, Pixel: cam.Project(leds[i].Position)))
            .Where(t => t.Pixel is { X: > 20 and < 1260, Y: > 20 and < 700 })
            .ToDictionary(t => t.i, t => new Observation(t.Pixel!.Value, 1f)), 0f);
        var stop = Distort(ideal, k1, focal);
        Assert.Contains(stop.ById.Values, o => Vector2.Distance(o.Pixel, new Vector2(640, 360)) > 600); // someone is in a corner

        var without = Verifier.Verify(stop, leds, focal);
        var with = Verifier.Verify(stop, leds, focal, k1: k1);
        output.WriteLine($"observed {stop.ById.Count}; flagged without k1 {without.Count}, with k1 {with.Count}");

        Assert.NotEmpty(without); // the reason the parameter exists
        Assert.Empty(with);
    }
}

public class UpAxisTests(ITestOutputHelper output)
{
    private static readonly SyntheticTree Tree = SyntheticTree.Cone();

    private static List<StopObservations> Stops(Func<SimCamera, SimCamera> change) =>
        SimCamera.Ring(8).Select((cam, i) => SyntheticObservations.Observe(Tree, change(cam), 0.5, seed: 100 + i)).ToList();

    /// <summary>The phone turned by <paramref name="degrees"/> around its viewing direction.</summary>
    private static SimCamera Rolled(SimCamera cam, float degrees) =>
        cam with { Rotation = cam.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees * MathF.PI / 180) };

    /// <param name="maxTiltDeg">5° with upright photos; the long axis of the LEDs seen is only roughly the trunk.</param>
    private void AssertUpright(ReconstructionResult r, double maxTiltDeg = 5)
    {
        Assert.True(r.Success, r.Error);
        var ids = r.Points.Keys.Order().ToArray();
        Vector3 Mean(IEnumerable<int> part) => part.Aggregate(Vector3.Zero, (a, id) => a + r.Points[id].Position) / (ids.Length / 3);
        var axis = Vector3.Normalize(Mean(ids.TakeLast(ids.Length / 3)) - Mean(ids.Take(ids.Length / 3))); // base → tip
        var tiltDeg = Math.Acos(Math.Clamp(axis.Y, -1f, 1f)) * 180 / Math.PI;
        var ys = r.Points.Values.Select(p => p.Position.Y).ToArray();
        output.WriteLine($"tilt {tiltDeg:F2} deg, y range {ys.Min():F3}..{ys.Max():F3}, warning: {r.Warning}");
        Assert.True(tiltDeg < maxTiltDeg, $"tilt {tiltDeg}");
        Assert.InRange(ys.Min(), -0.02f, 0.02f);
        Assert.InRange(ys.Max(), 1.95f, 2.05f);
    }

    [Fact]
    public void UprightCameras_NoWarning()
    {
        var r = Reconstructor.Solve(Stops(c => c), new ReconstructionOptions(InitialFovDegrees: 60));
        AssertUpright(r);
        Assert.Null(r.Warning);
    }

    [Theory]
    [InlineData(90f)]
    [InlineData(-90f)]
    public void RolledCameras_TreeStillAlongPlusY_WithWarning(float degrees)
    {
        var r = Reconstructor.Solve(Stops(c => Rolled(c, degrees)), new ReconstructionOptions(InitialFovDegrees: 60));
        AssertUpright(r);
        Assert.NotNull(r.Warning);
    }

    [Fact]
    public void RolledCameras_OnOneSideOfTheTree_AreBelieved_WithWarning()
    {
        // All stops within a third of the circle and rolled the same way: the cameras agree on an "up" that is sideways.
        // From the photos alone that cannot be told from a garland scanned upright, so the cameras win and the user is warned.
        var ring = SimCamera.Ring(24);
        var stops = Enumerable.Range(0, 8).Select(i => SyntheticObservations.Observe(Tree, Rolled(ring[i], 90), 0.5, seed: 100 + i)).ToList();
        var r = Reconstructor.Solve(stops, new ReconstructionOptions(InitialFovDegrees: 60));

        Assert.True(r.Success, r.Error);
        var ids = r.Points.Keys.Order().ToArray();
        Vector3 Mean(IEnumerable<int> part) => part.Aggregate(Vector3.Zero, (a, id) => a + r.Points[id].Position) / part.Count();
        var trunk = Vector3.Normalize(Mean(ids.TakeLast(ids.Length / 3)) - Mean(ids.Take(ids.Length / 3))); // base → tip
        Assert.InRange(trunk.Y, -0.2f, 0.2f); // lying down, as photographed
        Assert.Contains("sideways", r.Warning);
    }

    /// <summary>A garland along a wall: 3 m wide (x), sagging 30 cm in the middle, LED 0 on the left.</summary>
    private static SyntheticTree Garland()
    {
        var rng = new Random(4);
        var positions = Enumerable.Range(0, 200).Select(i =>
        {
            float u = i / 199f * 2 - 1; // -1..1 along the garland
            return new Vector3(1.5f * u, 1.5f + 0.3f * u * u + rng.NextSingle() * 0.1f, rng.NextSingle() * 0.3f);
        }).ToArray();
        return new SyntheticTree(positions, positions.Select(_ => -Vector3.UnitZ).ToArray());
    }

    [Fact]
    public void UprightCameras_SidewaysGarland_StaysAsScanned_WithWarning()
    {
        // Upright photos from an arc in front of the wall: the cameras agree on up, only the LED cloud is longer sideways.
        var garland = Garland();
        var stops = Enumerable.Range(0, 8).Select(i =>
        {
            var (sin, cos) = Math.SinCos((-50 + 100 * i / 7.0) * Math.PI / 180);
            var cam = SimCamera.LookAt(new Vector3((float)(3.5 * sin), 1.2f + 0.1f * (i % 3), (float)(-3.5 * cos)), new Vector3(0, 1.6f, 0), 1000, 1280, 720);
            return SyntheticObservations.Observe(garland, cam, 0.5, seed: 100 + i);
        }).ToList();

        var r = Reconstructor.Solve(stops, new ReconstructionOptions(InitialFovDegrees: 60));

        Assert.True(r.Success, r.Error);
        var ids = r.Points.Keys.Order().ToArray();
        Vector3 Mean(IEnumerable<int> part) => part.Aggregate(Vector3.Zero, (a, id) => a + r.Points[id].Position) / part.Count();
        var along = Vector3.Normalize(Mean(ids.Where(id => id >= 150)) - Mean(ids.Where(id => id < 50))); // left end → right end
        output.WriteLine($"garland direction {along}, warning: {r.Warning}");
        Assert.InRange(along.Y, -0.1f, 0.1f); // still lying across, not stood on end
        // The sagging middle is still below the ends.
        Assert.True(Mean(ids.Where(id => id is >= 80 and < 120)).Y < Mean(ids.Where(id => id is < 20 or >= 180)).Y);
        Assert.Contains("sideways", r.Warning);
    }

    [Fact]
    public void UpsideDownCameras_TreeStaysAsScanned_WithWarning()
    {
        // Every photo upside down: the cameras agree, the long axis fits, only the narrow end points the wrong way.
        var r = Reconstructor.Solve(Stops(c => Rolled(c, 180)), new ReconstructionOptions(InitialFovDegrees: 60));

        Assert.True(r.Success, r.Error);
        Assert.True(r.Points[r.Points.Keys.Max()].Position.Y < r.Points[r.Points.Keys.Min()].Position.Y); // tip below base, as photographed
        Assert.Contains("upside down", r.Warning);
    }
}
