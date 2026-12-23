using System.Diagnostics;
using System.Numerics;
using LightShow.Scanning.Simulation;

namespace LightShow.Scanning.Tests;

public class StopDecoderTests(ITestOutputHelper output)
{
    private static readonly SyntheticTree Tree = SyntheticTree.Cone();
    private static readonly CodeBook Codes = CodeBook.Create(400);
    private static readonly IReadOnlyList<SimCamera> Cams = SimCamera.Ring(8);

    /// <summary>A decoded id is wrong if it is not where that LED really is in the AllOnStart frame.</summary>
    private const float WrongIdPx = 1f;

    private sealed record Score(int Visible, int Decoded, int Wrong, float MaxError, double MeanError)
    {
        public double Rate => (double)Decoded / Visible;
    }

    /// <summary>
    /// "Visible" = drawn at least <paramref name="margin"/> px inside the AllOnStart image and at least
    /// <paramref name="minSeparation"/> px from every other drawn LED (closer ones are one optical blob).
    /// </summary>
    private static Score Evaluate(StopObservations obs, Vector2?[] truth, float margin, float minSeparation)
    {
        bool Inside(Vector2 p) => p.X >= margin && p.Y >= margin && p.X <= obs.Width - 1 - margin && p.Y <= obs.Height - 1 - margin;

        int visible = 0, decoded = 0, wrong = 0;
        float maxError = 0;
        double sumError = 0;
        for (var id = 0; id < truth.Length; id++)
        {
            if (truth[id] is not { } p || !Inside(p)) continue;
            var crowded = false;
            for (var other = 0; other < truth.Length && !crowded; other++)
                crowded = other != id && truth[other] is { } q && Vector2.Distance(p, q) < minSeparation;
            if (crowded) continue;
            visible++;
            if (obs.ById.ContainsKey(id)) decoded++;
        }
        foreach (var (id, o) in obs.ById)
        {
            var error = truth[id] is { } p ? Vector2.Distance(p, o.Pixel) : float.PositiveInfinity;
            if (error > WrongIdPx) wrong++;
            else
            {
                maxError = Math.Max(maxError, error);
                sumError += error;
            }
        }
        return new Score(visible, decoded, wrong, maxError, sumError / Math.Max(1, obs.ById.Count - wrong));
    }

    [Fact]
    public void Decode_NoShake_AllVisibleDecoded()
    {
        for (var stop = 0; stop < Cams.Count; stop++)
        {
            var capture = SyntheticFrames.Render(Tree, Cams[stop], Codes, 0, 0, seed: stop, out var truth);
            var obs = StopDecoder.Decode(capture, Codes);
            var all = Evaluate(obs, truth, margin: 6, minSeparation: 0);
            var s = Evaluate(obs, truth, margin: 6, minSeparation: 3);
            output.WriteLine($"stop {stop}: {s} rate {s.Rate:P1}; incl. merged pairs {all.Decoded}/{all.Visible} = {all.Rate:P1}");

            Assert.Equal(0, s.Wrong);
            Assert.True(s.Rate >= 0.98, $"stop {stop}: decoded {s.Decoded}/{s.Visible}");
            Assert.True(s.MaxError < 0.5f, $"stop {stop}: max pixel error {s.MaxError}");
            Assert.Equal(0f, obs.DriftPixels, 0.2f);
        }
    }

    [Fact]
    public void Decode_Shake8px1deg_NoWrongIds()
    {
        for (var stop = 0; stop < Cams.Count; stop++)
        {
            var capture = SyntheticFrames.Render(Tree, Cams[stop], Codes, 8, 1, seed: 100 + stop, out var truth);
            var obs = StopDecoder.Decode(capture, Codes);
            // Margin: an LED must stay in view in every frame. Two frames differ by up to 16 px of
            // translation plus 2 degrees about the center (~26 px at the corners).
            var all = Evaluate(obs, truth, margin: 48, minSeparation: 0);
            var s = Evaluate(obs, truth, margin: 48, minSeparation: 3);
            output.WriteLine($"stop {stop}: {s} rate {s.Rate:P1}; incl. merged pairs {all.Decoded}/{all.Visible} = {all.Rate:P1}; drift {obs.DriftPixels:F1}");

            Assert.Equal(0, s.Wrong);
            Assert.True(s.MaxError < 1f, $"stop {stop}: max pixel error {s.MaxError}");
            Assert.True(s.Rate >= 0.95, $"stop {stop}: decoded {s.Decoded}/{s.Visible}");
        }
    }

    [Fact]
    public void Decode_MergedBlobs_Rejected()
    {
        // 6 x 4 grid of LEDs 40 px apart, facing the camera. For every pair (a, b), b is moved to 1 px
        // beside a: their blobs merge and blink with the OR of both codes, which may look like a third LED.
        const int n = 24;
        var codes = CodeBook.Create(n);
        var cam = SimCamera.LookAt(new Vector3(0, 1, -2.5f), new Vector3(0, 1, 0), 1000, 320, 240);
        var normals = Enumerable.Repeat(-Vector3.UnitZ, n).ToArray();
        var grid = Enumerable.Range(0, n).Select(i => new Vector3((i % 6 - 2.5f) * 0.1f, 1 + (i / 6 - 1.5f) * 0.1f, 0)).ToArray();

        int pairs = 0, mergedReturned = 0, orLooksLikeThird = 0;
        for (var a = 0; a < n; a++)
            for (var b = a + 1; b < n; b++)
            {
                var positions = (Vector3[])grid.Clone();
                positions[b] = positions[a] + new Vector3(0.0025f, 0, 0); // 2.5 mm at 2.5 m, f = 1000 -> 1 px
                var capture = SyntheticFrames.Render(new SyntheticTree(positions, normals), cam, codes, 0, 0, seed: pairs, out var truth);
                Assert.Equal(1f, Vector2.Distance(truth[a]!.Value, truth[b]!.Value), 0.05f);

                var obs = StopDecoder.Decode(capture, codes);

                foreach (var (id, o) in obs.ById)
                    Assert.True(Vector2.Distance(truth[id]!.Value, o.Pixel) <= WrongIdPx, $"pair ({a},{b}): id {id} reported at {o.Pixel}");
                var missing = Enumerable.Range(0, n).Where(id => id != a && id != b && !obs.ById.ContainsKey(id)).ToArray();
                Assert.True(missing.Length == 0, $"pair ({a},{b}): undisturbed LEDs {string.Join(",", missing)} not decoded");

                pairs++;
                if (obs.ById.ContainsKey(a) || obs.ById.ContainsKey(b)) mergedReturned++;
                var or = Enumerable.Range(0, codes.Bits).Select(bit => codes.IsOn(a, bit) || codes.IsOn(b, bit)).ToArray();
                if (codes.Decode(or) is { } third && third != a && third != b) orLooksLikeThird++;
            }
        Assert.Equal(0, mergedReturned);
        Assert.True(orLooksLikeThird > 0, "no pair whose OR code looks like a third LED: the test proves nothing");
        output.WriteLine($"{pairs} pairs; merged pair reported as one of its own ids {mergedReturned}x; OR code equals a third LED's code (within 1 bit) for {orLooksLikeThird} pairs");
    }

    [Theory]
    [InlineData(2, 60, true)]    // a glint: far too faint to be (part of) the LED
    [InlineData(3, 200, false)]  // as bright as an LED: could be one merged into it
    public void Decode_OddBlobBesideAnLed_DropsItOnlyIfBrightEnoughToMatter(int size, int level, bool kept)
    {
        var codes = CodeBook.Create(40);
        var grid = new SyntheticTree(
            [.. Enumerable.Range(0, 40).Select(i => new Vector3(i % 8 * 0.1f - 0.35f, i / 8 * 0.1f + 0.8f, 0))],
            [.. Enumerable.Repeat(Vector3.UnitZ, 40)]);
        var capture = SyntheticFrames.Render(grid, SimCamera.LookAt(new Vector3(0, 1, 2), new Vector3(0, 1, 0), 600, 640, 480), codes, 0, 0, 1, out var truth);
        var frame = capture.PatternFrames[0];
        var pixels = (byte[])frame.Pixels.Clone();
        int x0 = (int)truth[3]!.Value.X + 4, y0 = (int)truth[3]!.Value.Y;
        for (int y = y0; y < y0 + size; y++)
            for (int x = x0; x < x0 + size; x++) pixels[y * 640 + x] = (byte)level;
        var patterns = capture.PatternFrames.ToArray();
        patterns[0] = new GrayImage(640, 480, pixels);

        var obs = StopDecoder.Decode(capture with { PatternFrames = patterns }, codes);

        Assert.Equal(kept, obs.ById.ContainsKey(3));
        Assert.Equal(kept ? 40 : 39, obs.ById.Count);
        Assert.All(obs.ById, o => Assert.True(Vector2.Distance(o.Value.Pixel, truth[o.Key]!.Value) < 1));
    }

    private static readonly SimCamera GridCam = SimCamera.LookAt(new Vector3(0, 1, 2), new Vector3(0, 1, 0), 600, 640, 480);
    private static readonly SyntheticTree Grid = new(
        [.. Enumerable.Range(0, 40).Select(i => new Vector3(i % 8 * 0.1f - 0.35f, i / 8 * 0.1f + 0.8f, 0))],
        [.. Enumerable.Repeat(Vector3.UnitZ, 40)]);

    /// <summary>The frame with a square of this gray level painted in.</summary>
    private static GrayImage Paint(GrayImage frame, int x0, int y0, int size, int level)
    {
        var pixels = (byte[])frame.Pixels.Clone();
        for (int y = y0; y < y0 + size; y++)
            for (int x = x0; x < x0 + size; x++) pixels[y * frame.Width + x] = (byte)level;
        return new GrayImage(frame.Width, frame.Height, pixels);
    }

    [Theory]
    [InlineData(false, true)]  // one misread bit alone is corrected
    [InlineData(true, false)]  // not for an LED with something faint and odd beside it
    public void Decode_LedWithAFaintOddBlobBesideIt_GetsNoBitCorrection(bool glint, bool kept)
    {
        var codes = CodeBook.Create(40);
        var capture = SyntheticFrames.Render(Grid, GridCam, codes, 0, 0, 1, out var truth);
        int x = (int)truth[3]!.Value.X, y = (int)truth[3]!.Value.Y;
        var patterns = capture.PatternFrames.ToArray();
        int lit = Enumerable.Range(0, codes.Bits).First(bit => codes.IsOn(3, bit));
        int other = Enumerable.Range(0, codes.Bits).First(bit => bit != lit);
        patterns[lit] = Paint(patterns[lit], x - 6, y - 6, 13, 10); // LED 3 missing in a frame where it is lit: one wrong bit
        if (glint) patterns[other] = Paint(patterns[other], x + 4, y, 2, 60);

        var obs = StopDecoder.Decode(capture with { PatternFrames = patterns }, codes);

        Assert.Equal(kept, obs.ById.ContainsKey(3));
        if (kept) Assert.Equal(0.5f, obs.ById[3].Quality);
        Assert.Equal(kept ? 40 : 39, obs.ById.Count);
    }

    [Theory]
    [InlineData(4, 60)]   // too dim to count as an LED, under 0.3 of its neighbour's brightness
    [InlineData(5, 60)]
    [InlineData(6, 60)]
    [InlineData(4, 100)]  // an LED in its own right
    [InlineData(5, 100)]
    [InlineData(6, 100)]
    public void Decode_DimLedCloseToABrightOne_NoIdAwayFromItsLed(int distance, int peak)
    {
        // 41 codes: LED 40 is drawn by hand, dim, beside LED 3, in every frame its code lights it.
        var codes = CodeBook.Create(41);
        var capture = SyntheticFrames.Render(Grid, GridCam, codes, 0, 0, 1, out var truth);
        var at = truth[3]!.Value + new Vector2(distance, 0);
        GrayImage Dim(GrayImage frame)
        {
            var pixels = (byte[])frame.Pixels.Clone();
            for (int y = (int)at.Y - 5; y <= (int)at.Y + 5; y++)
                for (int x = (int)at.X - 5; x <= (int)at.X + 5; x++)
                {
                    double d2 = (x - at.X) * (x - at.X) + (y - at.Y) * (y - at.Y);
                    pixels[y * frame.Width + x] = (byte)Math.Min(255, pixels[y * frame.Width + x] + peak * Math.Exp(-d2 / (2 * 1.2 * 1.2)));
                }
            return new GrayImage(frame.Width, frame.Height, pixels);
        }
        var with = new StopCapture(Dim(capture.AllOnStart), capture.AllOff,
            [.. capture.PatternFrames.Select((f, bit) => codes.IsOn(40, bit) ? Dim(f) : f)], Dim(capture.AllOnEnd));

        var obs = StopDecoder.Decode(with, codes);

        output.WriteLine($"{distance} px, peak {peak}: {obs.ById.Count} decoded, LED 3 {obs.ById.ContainsKey(3)}, LED 40 {obs.ById.ContainsKey(40)}");
        Assert.True(obs.ById.Count >= 39); // the other 39 are not touched
        Assert.All(obs.ById, o => Assert.True(Vector2.Distance(o.Value.Pixel, o.Key == 40 ? at : truth[o.Key]!.Value) < 2,
            $"LED {o.Key} at {o.Value.Pixel}"));
    }

    [Fact]
    public void Decode_SparseStopUnderShake_NoWrongIds()
    {
        // 3 to 12 LEDs in view, so pattern frames show 0 to about 6 blobs: too few for a safe alignment.
        var cam = SimCamera.LookAt(new Vector3(0, 1, -2.5f), new Vector3(0, 1, 0), 1000, 640, 480);
        int stops = 0, decoded = 0, empty = 0;
        for (var n = 3; n <= 12; n++)
        {
            var codes = CodeBook.Create(n);
            var normals = Enumerable.Repeat(-Vector3.UnitZ, n).ToArray();
            for (var seed = 0; seed < 12; seed++)
            {
                var rng = new Random(1000 * n + seed);
                var positions = Enumerable.Range(0, n).Select(_ => new Vector3(rng.NextSingle() - 0.5f, 0.6f + 0.8f * rng.NextSingle(), 0)).ToArray();
                var capture = SyntheticFrames.Render(new SyntheticTree(positions, normals), cam, codes, 8, 1, seed, out var truth);

                var obs = StopDecoder.Decode(capture, codes);

                foreach (var (id, o) in obs.ById)
                    Assert.True(Vector2.Distance(truth[id]!.Value, o.Pixel) <= WrongIdPx, $"{n} LEDs, seed {seed}: id {id} reported at {o.Pixel}, is at {truth[id]}");
                stops++;
                decoded += obs.ById.Count;
                if (obs.ById.Count == 0) empty++;
            }
        }
        output.WriteLine($"{stops} sparse stops: {decoded} LEDs decoded, {empty} stops empty");
    }

    [Fact]
    public void Decode_ReportsDrift()
    {
        var c = SyntheticFrames.Render(Tree, Cams[0], Codes, 0, 0, seed: 7);
        var shifted = c with { AllOnEnd = Shift(c.AllOnEnd, 12, 16) };

        var obs = StopDecoder.Decode(shifted, Codes);

        Assert.Equal(20f, obs.DriftPixels, 1f);
        Assert.NotEmpty(obs.ById);
    }

    [Fact]
    public void Decode_1280x720_WellUnderTwoSeconds()
    {
        var capture = SyntheticFrames.Render(Tree, Cams[3], Codes, 8, 1, seed: 5);
        StopDecoder.Decode(capture, Codes); // JIT
        var sw = Stopwatch.StartNew();
        StopDecoder.Decode(capture, Codes);
        output.WriteLine($"{capture.PatternFrames.Count + 3} frames decoded in {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Align_RecoversSimilarity_FromSubsetWithOutliers()
    {
        var rng = new Random(3);
        Vector2 Random() => new(rng.NextSingle() * 1280, rng.NextSingle() * 720);
        var reference = Enumerable.Range(0, 200).Select(_ => Random()).ToArray();
        var truth = new Similarity2D(1.03f, 2f * MathF.PI / 180, new Vector2(15, -9));
        var toMoving = truth.Inverse();
        var moving = reference.Where((_, i) => i % 2 == 0).Select(toMoving.Apply)
            .Concat(Enumerable.Range(0, 8).Select(_ => Random())).ToArray();

        var found = FrameAligner.Align(reference, moving);

        Assert.NotNull(found);
        foreach (var p in new[] { new Vector2(0, 0), new Vector2(1279, 0), new Vector2(0, 719), new Vector2(1279, 719) })
            Assert.True(Vector2.Distance(truth.Apply(p), found.Value.Apply(p)) < 0.05f);
        Assert.Null(FrameAligner.Align(reference, Enumerable.Range(0, 100).Select(_ => Random()).ToArray()));
    }

    [Fact]
    public void Align_RegularGrid_ShiftNearOnePitch_FindsTrueShift()
    {
        // 40 px grid moved by 37 px: sliding the points 3 px the other way lands them on the neighbouring
        // column, which fits everything but the first column and is the far smaller motion.
        var rng = new Random(4);
        var reference = (from y in Enumerable.Range(0, 8) from x in Enumerable.Range(0, 12) select new Vector2(100 + 40 * x, 100 + 40 * y)).ToArray();
        var shift = new Vector2(37, 0);
        var moving = reference.Where((_, i) => i % 2 == 0).Select(p => p - shift)
            .Concat(Enumerable.Range(0, 10).Select(_ => new Vector2(rng.NextSingle() * 640, rng.NextSingle() * 480))).ToArray();

        var found = FrameAligner.Align(reference, moving);

        Assert.NotNull(found);
        foreach (var p in new[] { new Vector2(100, 100), new Vector2(540, 380) })
            Assert.True(Vector2.Distance(p + shift, found.Value.Apply(p)) < 0.1f, $"{p} -> {found.Value.Apply(p)}");
    }

    private static GrayImage Shift(GrayImage image, int dx, int dy)
    {
        var pixels = new byte[image.Pixels.Length];
        Array.Fill(pixels, (byte)10);
        for (var y = Math.Max(0, dy); y < Math.Min(image.Height, image.Height + dy); y++)
            for (var x = Math.Max(0, dx); x < Math.Min(image.Width, image.Width + dx); x++)
                pixels[y * image.Width + x] = image[x - dx, y - dy];
        return new GrayImage(image.Width, image.Height, pixels);
    }

    [Fact]
    public void Detect_on_an_all_bright_1280x720_frame_is_fast_and_finds_nothing()
    {
        // A lamp switched on or the exposure jumped: the whole frame is one flat, bright plateau.
        var lit = new GrayImage(1280, 720, Enumerable.Repeat((byte)255, 1280 * 720).ToArray());
        var dark = new GrayImage(1280, 720, new byte[1280 * 720]);
        BlobDetector.Detect(lit, dark); // JIT
        var sw = Stopwatch.StartNew();
        var blobs = BlobDetector.Detect(lit, dark);
        var ms = sw.ElapsedMilliseconds;
        output.WriteLine($"all-bright 1280x720: {ms} ms");

        Assert.Empty(blobs);
        // The plan's bound, kept: beside the rest of the project (a Debug build) this took 106 to 134 ms in nine runs,
        // 5297 ms before the fix. Should it prove flaky, the rule is 4 x the median measured that way.
        Assert.True(ms < 200, $"{ms} ms");
    }

    [Fact]
    public void Detect_keeps_two_touching_leds_apart()
    {
        // Two 3x3 spots of 200 side by side with one column of 120 between them: one connected area, two peaks.
        var lit = Paint(Paint(Paint(new GrayImage(32, 32, new byte[32 * 32]), 9, 9, 3, 200), 12, 9, 3, 120), 13, 9, 3, 200);

        var blobs = BlobDetector.Detect(lit, new GrayImage(32, 32, new byte[32 * 32]));

        Assert.Equal(2, blobs.Count);
    }

    [Fact]
    public void Decode_drops_the_view_when_a_frame_has_another_size()
    {
        // An Android camera that switches resolution in the middle of a stop.
        var capture = SyntheticFrames.Render(Tree, Cams[3], Codes, 8, 1, seed: 5);
        var frames = capture.PatternFrames.ToArray();
        frames[2] = new GrayImage(640, 360, new byte[640 * 360]);
        var diagnostics = new DecodeDiagnostics();

        var result = StopDecoder.Decode(capture with { PatternFrames = frames }, Codes, diagnostics);

        Assert.Empty(result.ById);
        Assert.Equal(2, diagnostics.UnalignedFrame);
    }

    [Fact]
    public void Align_5000_points_is_fast_and_junk_is_refused_fast()
    {
        var rng = new Random(11);
        Vector2 Random() => new(rng.NextSingle() * 1280, rng.NextSingle() * 720);
        var reference = Enumerable.Range(0, 5000).Select(_ => Random()).ToArray();
        var shift = new Vector2(4, -3); // the motion that takes a moving point onto its reference point
        var half = reference.Where((_, i) => i % 2 == 0).Select(p => p - shift).ToArray();
        var junk = half.Take(1250).Concat(Enumerable.Range(0, 3750).Select(_ => Random())).ToArray();
        FrameAligner.Align(reference, half); // JIT

        var sw = Stopwatch.StartNew();
        var found = FrameAligner.Align(reference, half, 3, out var alignedWork);
        var alignedMs = sw.ElapsedMilliseconds;
        sw.Restart();
        var refused = FrameAligner.Align(reference, junk, 3, out var junkWork);
        var junkMs = sw.ElapsedMilliseconds;
        output.WriteLine($"5000 points: aligned in {alignedMs} ms ({alignedWork} hypotheses), junk refused in {junkMs} ms ({junkWork} hypotheses)");

        Assert.NotNull(found);
        foreach (var p in new[] { new Vector2(0, 0), new Vector2(1279, 0), new Vector2(0, 719), new Vector2(1279, 719) })
            Assert.True(Vector2.Distance(p + shift, found.Value.Apply(p)) < 0.1f);
        Assert.Null(refused);
        // The work is what is guaranteed, whatever the machine: without a consensus no more hypotheses are scored than
        // the limit plus the rest of the trial that reached it (259 322 here; 1 138 207 before there was a limit).
        Assert.InRange(junkWork, 1, FrameAligner.MaxScoredWithoutConsensus + 50_000);
        Assert.InRange(alignedWork, 1, 150_000);
        // Timing rule for this round: a bound from the plan stays while it passes reliably beside the rest of the project
        // (a Debug build); one that does not becomes 4 x the median measured that way. The plan asked for under 300 ms
        // each. Medians of three runs: 301 ms and 1763 ms, so 1200 ms and 7000 ms. A Release build takes about 40 ms and
        // 140 ms. (Before any fix: 2191 ms and 45179 ms.)
        Assert.True(alignedMs < 1200, $"aligned: {alignedMs} ms");
        Assert.True(junkMs < 7000, $"junk: {junkMs} ms");
    }

    [Fact]
    public void Align_a_dense_frame_with_many_stray_blobs_is_still_found()
    {
        // The limit on work must not cost a frame that can be aligned: 5000 LEDs, a quarter of the blobs are not LEDs.
        var rng = new Random(12);
        Vector2 Random() => new(rng.NextSingle() * 1280, rng.NextSingle() * 720);
        var reference = Enumerable.Range(0, 5000).Select(_ => Random()).ToArray();
        var shift = new Vector2(4, -3);
        var moving = reference.Take(1875).Select(p => p - shift).Concat(Enumerable.Range(0, 625).Select(_ => Random())).ToArray();

        var found = FrameAligner.Align(reference, moving);

        Assert.NotNull(found);
        Assert.True(Vector2.Distance(new Vector2(640, 360) + shift, found.Value.Apply(new Vector2(640, 360))) < 0.1f);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Decode_drops_the_view_when_an_all_on_frame_has_another_size(bool start)
    {
        var capture = SyntheticFrames.Render(Tree, Cams[3], Codes, 8, 1, seed: 5);
        var small = new GrayImage(640, 360, new byte[640 * 360]);
        var diagnostics = new DecodeDiagnostics();

        var result = StopDecoder.Decode(start ? capture with { AllOnStart = small } : capture with { AllOnEnd = small }, Codes, diagnostics);

        Assert.Empty(result.ById);
        Assert.Equal(float.PositiveInfinity, result.DriftPixels);
        // AllOnEnd counts as the frame after the last pattern frame; AllOnStart is no frame that failed to align.
        Assert.Equal(start ? -1 : Codes.Bits, diagnostics.UnalignedFrame);
    }
}
