using System.Numerics;
using LightShow.Core;
using LightShow.Scanning.Reconstruction;
using LightShow.Scanning.Simulation;

namespace LightShow.Scanning.Tests;

public class AssessmentTests(ITestOutputHelper output)
{
    private static List<LedRef> Chain(params (string Device, int Count)[] devices) =>
        devices.SelectMany(d => Enumerable.Range(0, d.Count).Select(i => new LedRef(d.Device, i))).ToList();

    private static ReconstructionResult Result(Dictionary<int, PointEstimate> points) => new(true, null, points, [], 1000, 0.5);

    private static PointEstimate Good(float x, float y = 0, float z = 0) => new(new Vector3(x, y, z), 4, 0.5, 30);

    [Fact]
    public void Assess_StatusRules()
    {
        // Device a: ids 0-6 on a line, device b: ids 7-8 never seen, device c: id 9 uncertain, id 10 never seen.
        var chain = Chain(("a", 7), ("b", 2), ("c", 2));
        var leds = LedAssessor.Assess(chain, Result(new()
        {
            [0] = Good(0f),
            [1] = new(new Vector3(0.1f, 0, 0), 2, 2.0, 5.0),   // exactly on every limit: still Measured
            [2] = new(new Vector3(0.2f, 0, 0), 3, 2.1, 30),    // residual too high
            [3] = new(new Vector3(0.3f, 0, 0), 3, 1.0, 4.9),   // rays too parallel
            [4] = new(new Vector3(0.4f, 0, 0), 1, 0.0, 30),    // single observation
            [6] = Good(0.6f),
            [9] = new(new Vector3(5, 5, 5), 1, 0, 0),
            [99] = Good(9f),                                   // id outside the chain: ignored
        }));

        Assert.Equal(chain, leds.Select(l => l.Ref));
        Assert.Equal(
            [LedStatus.Measured, LedStatus.Measured, LedStatus.Uncertain, LedStatus.Uncertain, LedStatus.Uncertain,
             LedStatus.Interpolated, LedStatus.Measured, LedStatus.Interpolated, LedStatus.Interpolated, LedStatus.Uncertain, LedStatus.Interpolated],
            leds.Select(l => l.Status));
        Assert.Equal([4, 2, 3, 3, 1, 0, 4, 0, 0, 1, 0], leds.Select(l => l.Observations));

        Assert.Equal(1f, leds[0].Confidence);
        Assert.All(leds, l => Assert.InRange(l.Confidence, 0f, 1f));
        Assert.All(leds.Skip(1), l => Assert.True(l.Confidence < 1f || l is { Status: LedStatus.Measured, Observations: >= 4 }));
        Assert.True(leds[1].Confidence < 1f);
        Assert.True(leds[1].Confidence > leds[2].Confidence, "measured beats uncertain");
        Assert.True(leds[2].Confidence > leds[5].Confidence, "uncertain beats interpolated");

        // b has nothing at all on its device: centroid of all measured LEDs (0, 0.1, 0.6 → x = 0.7/3).
        Assert.Equal(0.7f / 3, leds[7].Position.X, 1e-5f);
        Assert.Equal(leds[7].Position, leds[8].Position);
        // c has no measured LED: centroid of the device's own (uncertain) estimates.
        Assert.Equal(new Vector3(5, 5, 5), leds[10].Position);
    }

    [Fact]
    public void Assess_InterpolatesMissingBetweenNeighbors()
    {
        var points = Enumerable.Range(0, 10).Where(i => i is not (0 or 5 or 8 or 9))
            .ToDictionary(i => i, i => Good(0, (i - 4) * 0.1f));
        var leds = LedAssessor.Assess(Chain(("a", 10)), Result(points));

        Assert.Equal(LedStatus.Interpolated, leds[5].Status);
        Assert.Equal(0f, leds[4].Position.Y);
        Assert.Equal(0.2f, leds[6].Position.Y, 1e-6f);
        Assert.Equal(0f, leds[5].Position.X);
        Assert.Equal(0.1f, leds[5].Position.Y, 1e-6f);
        Assert.Equal(0f, leds[5].Position.Z);
        // Chain ends copy the nearest measured LED.
        Assert.Equal(leds[1].Position, leds[0].Position);
        Assert.Equal(leds[7].Position, leds[8].Position);
        Assert.Equal(leds[7].Position, leds[9].Position);
        Assert.All(new[] { 0, 8, 9 }, i => Assert.Equal(LedStatus.Interpolated, leds[i].Status));
    }

    [Fact]
    public void Assess_InterpolationDoesNotCrossDevices()
    {
        // b0 is missing; a's last LED must not be used as its neighbor.
        var leds = LedAssessor.Assess(Chain(("a", 2), ("b", 3)), Result(new()
        {
            [0] = Good(0), [1] = Good(0.1f), [3] = Good(7), [4] = Good(7.1f),
        }));
        Assert.Equal(new Vector3(7, 0, 0), leds[2].Position);
    }

    [Fact]
    public void Assess_FlagsChainOutlier()
    {
        var points = Enumerable.Range(0, 12).ToDictionary(i => i, i => Good(i * 0.1f));
        points[5] = Good(0.5f, 1f); // 1 m off the string
        points.Remove(8);           // a gap must not turn its neighbors into outliers
        var leds = LedAssessor.Assess(Chain(("a", 12)), Result(points));

        Assert.Equal(LedStatus.Uncertain, leds[5].Status);
        Assert.True(leds[5].Confidence < 1f);
        Assert.All(leds.Where((_, i) => i is not (5 or 8)), l => Assert.Equal(LedStatus.Measured, l.Status));
        // The outlier is no anchor for interpolation either.
        Assert.Equal(0.8f, leds[8].Position.X, 1e-5f);
    }

    [Fact]
    public void Assess_WallMode_SingleViewIsMeasured()
    {
        var stop = new StopObservations(1280, 720, Enumerable.Range(0, 9).Where(i => i != 4)
            .ToDictionary(i => i, i => new Observation(new Vector2(100 + 100 * i, 300), 1)), 0);
        var r = Reconstructor.Solve2D(stop, wallWidth: 1.6f);
        Assert.True(r.Success, r.Error);
        var chain = Chain(("wall", 9));

        var leds = LedAssessor.Assess(chain, r, ScanMode.Wall2D);
        Assert.All(leds.Where((_, i) => i != 4), l => Assert.Equal(LedStatus.Measured, l.Status));
        Assert.All(leds.Where((_, i) => i != 4), l => Assert.Equal(0.7f, l.Confidence, 1e-6f));
        Assert.Equal(LedStatus.Interpolated, leds[4].Status);
        Assert.Equal((leds[3].Position + leds[5].Position) / 2, leds[4].Position);

        // The same result judged by the 3D rules (the default) has nothing measured.
        Assert.All(LedAssessor.Assess(chain, r), l => Assert.NotEqual(LedStatus.Measured, l.Status));
    }

    [Fact]
    public void Assess_ConfidenceNeverAboveOne()
    {
        var leds = LedAssessor.Assess(Chain(("a", 2)), Result(new() { [0] = new(Vector3.Zero, 50, 0.1, 40), [1] = new(Vector3.UnitX, 4, 0.1, 40) }));
        Assert.All(leds, l => Assert.Equal(1f, l.Confidence));
    }

    [Fact]
    public void Verify_FlagsMovedLeds()
    {
        var tree = SyntheticTree.Cone();
        var stops = SimCamera.Ring(8).Select((cam, i) => SyntheticObservations.Observe(tree, cam, 0.5, seed: 100 + i)).ToList();
        var r = Reconstructor.Solve(stops, new ReconstructionOptions(InitialFovDegrees: 60));
        Assert.True(r.Success, r.Error);
        var leds = LedAssessor.Assess(Enumerable.Range(0, 400).Select(i => new LedRef("tree", i)).ToList(), r);

        // A fresh viewpoint between two ring stops, a bit closer and higher.
        var verifyCam = SimCamera.LookAt(new Vector3(1.6f, 1.7f, 1.6f), new Vector3(0, 1, 0), 1000, 1280, 720);
        // Candidates to move: measured, and far enough from the lower image edge to stay in frame.
        var visible = SyntheticObservations.Observe(tree, verifyCam, 0, seed: 1).ById
            .Where(kv => leds[kv.Key].Status == LedStatus.Measured && kv.Value.Pixel.Y < 720 - 150).Select(kv => kv.Key).Order().ToArray();
        var moved = Enumerable.Range(1, 5).Select(k => visible[k * visible.Length / 6]).ToArray();

        // Someone bumped the tree: 5 LEDs hang 15 cm lower than when they were scanned.
        var positions = (Vector3[])tree.Positions.Clone();
        foreach (var id in moved) positions[id] -= new Vector3(0, 0.15f, 0);
        var stop = SyntheticObservations.Observe(tree with { Positions = positions }, verifyCam, 0.5, seed: 7);
        Assert.All(moved, id => Assert.True(stop.ById.ContainsKey(id)));

        var issues = Verifier.Verify(stop, leds, r.FocalPixels);
        var flagged = issues.Select(i => i.Led.LocalIndex).ToHashSet();
        // Interpolated LEDs were never measured: when the new stop sees one far from its guessed position,
        // that report is correct, not a false positive.
        var misplacedGuesses = flagged.Where(id => leds[id].Status == LedStatus.Interpolated).ToArray();
        var falsePositives = flagged.Except(moved).Except(misplacedGuesses).ToArray();
        output.WriteLine($"observed {stop.ById.Count}, statuses: {string.Join(", ", leds.GroupBy(l => l.Status).Select(g => $"{g.Key} {g.Count()}"))}");
        output.WriteLine($"flagged {flagged.Count}: moved {moved.Count(flagged.Contains)}/5, false positives {falsePositives.Length}" +
                         $" [{string.Join(", ", falsePositives)}], interpolated LEDs seen elsewhere {misplacedGuesses.Length} [{string.Join(", ", misplacedGuesses)}]");
        output.WriteLine($"errors px: {string.Join(", ", issues.Select(i => $"{i.Led.LocalIndex}={i.ErrorPx:F1}"))}");

        Assert.All(moved, id => Assert.Contains(id, flagged));
        Assert.True(falsePositives.Length <= 2, $"{falsePositives.Length} false positives");
        Assert.All(issues, i => Assert.True(i.ErrorPx > 6 && i.Observed is not null));

        // Unchanged tree: nothing (or next to nothing) to report.
        var clean = Verifier.Verify(SyntheticObservations.Observe(tree, verifyCam, 0.5, seed: 7), leds, r.FocalPixels);
        var cleanMeasured = clean.Count(i => leds[i.Led.LocalIndex].Status != LedStatus.Interpolated);
        output.WriteLine($"unchanged tree: flagged {clean.Count}, of them not interpolated {cleanMeasured}");
        Assert.True(cleanMeasured <= 2);
    }

    [Fact]
    public void Verify_SkipsLedsWithoutPosition()
    {
        var tree = SyntheticTree.Cone();
        var cam = SimCamera.LookAt(new Vector3(1.6f, 1.7f, 1.6f), new Vector3(0, 1, 0), 1000, 1280, 720);
        var stop = SyntheticObservations.Observe(tree, cam, 0, seed: 1);
        var leds = tree.Positions.Select((p, i) => new Led { Ref = new LedRef("tree", i), Position = p, Confidence = 1 }).ToList();
        Assert.Empty(Verifier.Verify(stop, leds, 1000));

        // Placeholders at the origin with confidence 0: seen by the stop, but there is nothing to verify.
        var placeholders = stop.ById.Keys.Order().Take(10).ToArray();
        foreach (var id in placeholders)
            leds[id] = new Led { Ref = leds[id].Ref, Status = LedStatus.Interpolated };
        Assert.Empty(Verifier.Verify(stop, leds, 1000));

        // With a confidence they are guesses again, and wrong ones.
        foreach (var id in placeholders) leds[id].Confidence = 0.1f;
        Assert.Equal(placeholders, Verifier.Verify(stop, leds, 1000).Select(i => i.Led.LocalIndex));
    }

    [Fact]
    public void Verify_TooFewMatches_ReturnsEmpty()
    {
        var leds = Enumerable.Range(0, 20).Select(i => new Led { Ref = new LedRef("a", i), Position = new Vector3(i * 0.1f, 0, 0) }).ToList();
        var stop = new StopObservations(1280, 720, new Dictionary<int, Observation> { [0] = new(new Vector2(10, 10), 1), [1] = new(new Vector2(900, 30), 1) }, 0);
        Assert.Empty(Verifier.Verify(stop, leds, 1000));
    }

    /// <summary>20 LEDs of one device 5 cm apart on a line, all well measured; <paramref name="moved"/> sits 1 m off the string.</summary>
    private static List<Led> StringWithOneOff(int moved)
    {
        var points = Enumerable.Range(0, 20).ToDictionary(i => i, i => new PointEstimate(new Vector3(i * 0.05f, i == moved ? 1 : 0, 0), 2, 0, 10));
        return LedAssessor.Assess(Chain(("a", 20)), Result(points));
    }

    [Fact]
    public void An_end_led_far_from_its_string_is_uncertain()
    {
        var leds = StringWithOneOff(0);
        Assert.Equal(LedStatus.Uncertain, leds[0].Status);
        Assert.Equal(LedStatus.Measured, leds[1].Status);

        leds = StringWithOneOff(19);
        Assert.Equal(LedStatus.Uncertain, leds[19].Status);
        Assert.Equal(LedStatus.Measured, leds[18].Status);
    }

    [Fact]
    public void A_wrong_second_led_leaves_the_first_measured()
    {
        var leds = StringWithOneOff(1);
        Assert.Equal(LedStatus.Uncertain, leds[1].Status);
        Assert.Equal(LedStatus.Measured, leds[0].Status);
    }
}
