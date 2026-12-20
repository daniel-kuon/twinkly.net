using System.Diagnostics;
using System.Numerics;
using LightShow.Scanning.Simulation;

namespace LightShow.Scanning.Tests;

public class SimulationTests
{
    private static readonly Vector3 TreeCenter = new(0, 1, 0);

    /// <summary>Intensity-weighted centroid above <paramref name="threshold"/> in a window around <paramref name="near"/>.</summary>
    private static Vector2 Centroid(GrayImage img, Vector2 near, int radius = 6, int threshold = 40)
    {
        double sum = 0, sx = 0, sy = 0;
        for (var y = Math.Max(0, (int)near.Y - radius); y <= Math.Min(img.Height - 1, (int)near.Y + radius); y++)
            for (var x = Math.Max(0, (int)near.X - radius); x <= Math.Min(img.Width - 1, (int)near.X + radius); x++)
            {
                if (img[x, y] < threshold) continue;
                sum += img[x, y];
                sx += x * (double)img[x, y];
                sy += y * (double)img[x, y];
            }
        return sum == 0 ? new Vector2(float.NaN) : new Vector2((float)(sx / sum), (float)(sy / sum));
    }

    /// <summary>One LED at the tree center facing the camera: projects exactly to the principal point.</summary>
    private static (SyntheticTree Tree, SimCamera Cam) SingleLed()
    {
        var cam = SimCamera.LookAt(new Vector3(0, 1, -3), TreeCenter, 1000, 1280, 720);
        return (new SyntheticTree([TreeCenter], [-Vector3.UnitZ]), cam);
    }

    [Fact]
    public void Cone_HasRequestedCount_AndHeight()
    {
        var tree = SyntheticTree.Cone();
        Assert.Equal(400, tree.Positions.Length);
        Assert.Equal(400, tree.OutwardNormals.Length);
        Assert.All(tree.Positions, p => Assert.InRange(p.Y, 0f, 2f));
        Assert.True(tree.Positions.Max(p => p.Y) > 1.8f);
        Assert.True(tree.Positions.Min(p => p.Y) < 0.2f);
        Assert.All(tree.Positions, p => Assert.True(new Vector2(p.X, p.Z).Length() < 0.6f + 0.06f));
        Assert.All(tree.OutwardNormals, n => Assert.Equal(1f, n.Length(), 1e-4f));
        // Normals point away from the trunk axis.
        Assert.All(tree.Positions.Zip(tree.OutwardNormals).Where(p => p.First.Y < 1.5f),
            p => Assert.True(Vector2.Dot(new Vector2(p.First.X, p.First.Z), new Vector2(p.Second.X, p.Second.Z)) > 0));
    }

    [Fact]
    public void Cone_IsDeterministicPerSeed()
    {
        Assert.Equal(SyntheticTree.Cone(seed: 3).Positions, SyntheticTree.Cone(seed: 3).Positions);
        Assert.NotEqual(SyntheticTree.Cone(seed: 3).Positions, SyntheticTree.Cone(seed: 4).Positions);
    }

    [Fact]
    public void Ring_CamerasSeeTreeCenter()
    {
        var cams = SimCamera.Ring(12);
        Assert.Equal(12, cams.Count);
        foreach (var cam in cams)
        {
            var px = cam.Project(TreeCenter);
            Assert.NotNull(px);
            Assert.True(Vector2.Distance(px.Value, new Vector2(640, 360)) < 5, $"center at {px}");
            Assert.InRange(cam.Position.Y, 0.9f, 1.5f);
            Assert.Equal(2.5f, new Vector2(cam.Position.X, cam.Position.Z).Length(), 1e-3f);
        }
        // Cameras surround the tree: every quadrant is occupied.
        Assert.Equal(4, cams.Select(c => (c.Position.X > 0, c.Position.Z > 0)).Distinct().Count());
    }

    [Fact]
    public void Camera_Convention_XRight_YDown_ZForward_RightHanded()
    {
        var cam = SimCamera.LookAt(new Vector3(0, 1, -3), TreeCenter, 1000, 1280, 720);
        var center = new Vector2(640, 360);

        // Rotation is world-from-camera: it maps camera axes to world directions.
        AssertClose(Vector3.UnitZ, Vector3.Transform(Vector3.UnitZ, cam.Rotation));  // forward
        AssertClose(-Vector3.UnitY, Vector3.Transform(Vector3.UnitY, cam.Rotation)); // image down = world down
        AssertClose(-Vector3.UnitX, Vector3.Transform(Vector3.UnitX, cam.Rotation)); // image right = world -X here

        Assert.Equal(center, cam.Project(TreeCenter)!.Value);
        // World is right-handed with +Y up, so looking along +Z puts +X on the viewer's LEFT.
        var plusX = cam.Project(new Vector3(0.5f, 1, 0))!.Value;
        Assert.Equal(640 - 1000 * 0.5 / 3, plusX.X, 1e-2);
        Assert.Equal(360, plusX.Y, 1e-2);
        // Higher in the world is a smaller v (image Y points down).
        var higher = cam.Project(new Vector3(0, 1.3f, 0))!.Value;
        Assert.Equal(640, higher.X, 1e-2);
        Assert.Equal(360 - 1000 * 0.3 / 3, higher.Y, 1e-2);

        Assert.Null(cam.Project(new Vector3(0, 1, -4))); // behind
    }

    private static void AssertClose(Vector3 expected, Vector3 actual) =>
        Assert.True(Vector3.Distance(expected, actual) < 1e-5f, $"expected {expected}, got {actual}");

    [Fact]
    public void Observe_OccludesBackSide()
    {
        var tree = SyntheticTree.Cone();
        foreach (var cam in SimCamera.Ring(12))
        {
            var obs = SyntheticObservations.Observe(tree, cam, 0, seed: 1);
            Assert.Equal((1280, 720, 0f), (obs.Width, obs.Height, obs.DriftPixels));
            Assert.InRange(obs.ById.Count / 400.0, 0.35, 0.75);
            foreach (var (id, o) in obs.ById)
            {
                Assert.Equal(1f, o.Quality);
                Assert.Equal(cam.Project(tree.Positions[id])!.Value, o.Pixel); // no noise: exact projection
                var toCam = Vector3.Normalize(cam.Position - tree.Positions[id]);
                Assert.True(Vector3.Dot(tree.OutwardNormals[id], toCam) >= -0.2f);
            }
        }
    }

    [Fact]
    public void Observe_AddsNoise_AndDropsLedsOutsideImage()
    {
        var tree = SyntheticTree.Cone();
        var cam = SimCamera.Ring(12)[0];
        var clean = SyntheticObservations.Observe(tree, cam, 0, 1);
        var noisy = SyntheticObservations.Observe(tree, cam, 1.0, 1);
        var errors = clean.ById.Keys.Intersect(noisy.ById.Keys)
            .Select(id => Vector2.Distance(clean.ById[id].Pixel, noisy.ById[id].Pixel)).ToArray();
        // Rayleigh distributed with sigma 1: mean ≈ 1.25.
        Assert.InRange(errors.Average(), 0.9, 1.6);
        Assert.Equal(noisy.ById.Values.Select(o => o.Pixel),
            SyntheticObservations.Observe(tree, cam, 1.0, 1).ById.Values.Select(o => o.Pixel));

        // Long lens: most of the tree falls outside the frame.
        var tele = SyntheticObservations.Observe(tree, cam with { Focal = 5000 }, 0, 1);
        Assert.InRange(tele.ById.Count, 1, clean.ById.Count / 2);
        Assert.All(tele.ById.Values, o =>
        {
            Assert.InRange(o.Pixel.X, 0, 1279);
            Assert.InRange(o.Pixel.Y, 0, 719);
        });
    }

    [Fact]
    public void Render_FrameLayout_FollowsCodeBook()
    {
        var tree = SyntheticTree.Cone(leds: 50);
        var cam = SimCamera.Ring(8)[2];
        var codes = CodeBook.Create(50);
        var capture = SyntheticFrames.Render(tree, cam, codes, 0, 0, seed: 5);
        var visible = SyntheticObservations.Observe(tree, cam, 0, 1).ById;

        Assert.Equal(codes.Bits, capture.PatternFrames.Count);
        Assert.Equal((1280, 720), (capture.AllOff.Width, capture.AllOff.Height));

        // Background: dark, noisy, no blobs.
        Assert.InRange(capture.AllOff.Pixels.Average(p => (double)p), 9, 11);
        Assert.True(capture.AllOff.Pixels.Max() < 40);
        Assert.True(capture.AllOff.Pixels.Distinct().Count() > 5);

        // LEDs whose blob is not merged with a neighbour's.
        var isolated = visible.Where(a => visible.All(b => a.Key == b.Key || Vector2.Distance(a.Value.Pixel, b.Value.Pixel) > 14)).ToList();
        Assert.True(isolated.Count >= 10);
        foreach (var (id, o) in isolated)
        {
            foreach (var allOn in new[] { capture.AllOnStart, capture.AllOnEnd })
            {
                Assert.True(Vector2.Distance(o.Pixel, Centroid(allOn, o.Pixel)) < 0.3f, $"led {id}");
                Assert.InRange(Peak(allOn, o.Pixel), 150, 255);
            }
            for (var bit = 0; bit < codes.Bits; bit++)
                Assert.Equal(codes.IsOn(id, bit), Peak(capture.PatternFrames[bit], o.Pixel) > 100);
        }

        // Occluded LEDs are never drawn.
        foreach (var id in Enumerable.Range(0, 50).Where(i => !visible.ContainsKey(i)))
            if (cam.Project(tree.Positions[id]) is { } px && visible.Values.All(o => Vector2.Distance(o.Pixel, px) > 14)
                && px.X is > 8 and < 1270 && px.Y is > 8 and < 710)
                Assert.True(Peak(capture.AllOnStart, px) < 40, $"occluded led {id} drawn");
    }

    private static int Peak(GrayImage img, Vector2 at)
    {
        var max = 0;
        for (var y = (int)at.Y - 1; y <= (int)at.Y + 2; y++)
            for (var x = (int)at.X - 1; x <= (int)at.X + 2; x++)
                if (x >= 0 && y >= 0 && x < img.Width && y < img.Height)
                    max = Math.Max(max, img[x, y]);
        return max;
    }

    [Fact]
    public void Render_BlobIsGaussian_Peak220_Sigma1_2()
    {
        var (tree, cam) = SingleLed();
        var img = SyntheticFrames.Render(tree, cam, CodeBook.Create(1), 0, 0, 1).AllOnStart;
        Assert.InRange(img[640, 360], 205, 235);
        // exp(-4/(2*1.2²)) = 0.25 → 10 + 210*0.25 ≈ 62 at two pixels out.
        Assert.InRange(img[642, 360], 50, 75);
        Assert.InRange(img[640, 358], 50, 75);
        Assert.True(img[648, 360] < 30);
    }

    [Fact]
    public void Render_ShakesEachFrameIndependently_WithinBounds()
    {
        var (tree, cam) = SingleLed();
        var center = new Vector2(640, 360);
        var capture = SyntheticFrames.Render(tree, cam, CodeBook.Create(1), 8, 1, seed: 2);
        // A LED at the image center is unaffected by rotation about the center: offset = translation only.
        var offsets = new[] { capture.AllOnStart, capture.AllOnEnd }
            .Select(f => Centroid(f, center, radius: 14) - center).ToArray();
        Assert.All(offsets, o =>
        {
            Assert.InRange(MathF.Abs(o.X), 0, 8.3f);
            Assert.InRange(MathF.Abs(o.Y), 0, 8.3f);
        });
        Assert.True(Vector2.Distance(offsets[0], offsets[1]) > 0.5f, "start and end frames share one shake");

        // Many seeds: translation spans most of ±8 px on both axes.
        var many = Enumerable.Range(0, 30)
            .Select(s => Centroid(SyntheticFrames.Render(tree, cam, CodeBook.Create(1), 8, 0, s).AllOnStart, center, 14) - center).ToArray();
        Assert.True(many.Max(o => o.X) > 4 && many.Min(o => o.X) < -4 && many.Max(o => o.Y) > 4 && many.Min(o => o.Y) < -4);
    }

    [Fact]
    public void Render_ShakeRotation_IsAboutImageCenter_WithinBounds()
    {
        // LED 300 px right of the image center; pure rotation of up to ±1° moves it ≤ 300*sin(1°) ≈ 5.2 px vertically.
        var cam = SimCamera.LookAt(new Vector3(0, 1, -3), TreeCenter, 1000, 1280, 720);
        var tree = new SyntheticTree([new Vector3(-0.9f, 1, 0)], [-Vector3.UnitZ]);
        var home = cam.Project(tree.Positions[0])!.Value;
        Assert.Equal(new Vector2(940, 360), home);

        var dys = Enumerable.Range(0, 30)
            .Select(s => Centroid(SyntheticFrames.Render(tree, cam, CodeBook.Create(1), 0, 1, s).AllOnStart, home, 8) - home).ToArray();
        Assert.All(dys, d =>
        {
            Assert.InRange(MathF.Abs(d.Y), 0, 5.4f);
            Assert.InRange(MathF.Abs(d.X), 0, 0.3f); // 300*(1-cos 1°) ≈ 0.05
        });
        Assert.True(dys.Max(d => d.Y) > 2 && dys.Min(d => d.Y) < -2);
    }

    [Fact]
    public void Render_IsDeterministic_AndFast()
    {
        var tree = SyntheticTree.Cone();
        var cam = SimCamera.Ring(12)[0];
        var codes = CodeBook.Create(400);
        SyntheticFrames.Render(tree, cam, codes, 8, 1, 7); // warm up JIT
        var sw = Stopwatch.StartNew();
        var a = SyntheticFrames.Render(tree, cam, codes, 8, 1, 7);
        sw.Stop();
        var b = SyntheticFrames.Render(tree, cam, codes, 8, 1, 7);

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"render took {sw.Elapsed}");
        Assert.Equal(a.AllOnEnd.Pixels, b.AllOnEnd.Pixels);
        Assert.Equal(a.PatternFrames[3].Pixels, b.PatternFrames[3].Pixels);
        Assert.NotEqual(a.AllOnStart.Pixels, SyntheticFrames.Render(tree, cam, codes, 8, 1, 8).AllOnStart.Pixels);
    }
}
