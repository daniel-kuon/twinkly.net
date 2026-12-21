using System.Diagnostics;
using System.Numerics;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>One run through the patterns.</summary>
public sealed record StopPass(StopCapture Capture, StopObservations Observations, DecodeDiagnostics Diagnostics);

/// <summary>What one camera stop gave.</summary>
/// <param name="Observations">All passes together, in the first pass's picture.</param>
/// <param name="Retake">The stop should be taken again: the camera moved more than the threshold between the first and the
/// last picture of a pass (or the movement could not be measured), or <see cref="UnseenChanges"/> is not 0.</param>
public sealed record StopResult(IReadOnlyList<StopPass> Passes, StopObservations Observations, bool Retake)
{
    /// <summary>Pictures taken at the longest hold without the camera having shown the pattern change, although the
    /// pattern was sent a second time: such a picture may show the previous pattern, and its bit would be wrong.</summary>
    public int UnseenChanges { get; init; }
}

/// <summary>Captures one camera stop: shows all-on, all-off, the code patterns and all-on again on the lights, takes a
/// camera picture of each and decodes them.</summary>
public sealed class StopCaptureService
{
    /// <summary>How long the lit string is shown before the camera is locked and the first picture taken: an automatic camera
    /// needs the lights to focus on (in a dark room it has nothing else), the controller a moment to start showing frames.</summary>
    public TimeSpan Warmup { get; set; } = TimeSpan.FromSeconds(1.5);
    /// <summary>Take each pattern's picture as soon as the camera shows the change, instead of after <see cref="Hold"/>.
    /// The first two pictures (all on, all off) are always taken after <see cref="Hold"/>: they tell where the lights are,
    /// and only there the change is watched, so a person walking through the picture does not count.</summary>
    public bool WaitForChange { get; set; } = true;
    /// <summary>How long a pattern is shown before its picture is taken (one more camera frame is skipped on top).</summary>
    public TimeSpan Hold { get; set; } = TimeSpan.FromMilliseconds(400);
    /// <summary>The longest wait for the camera to show a pattern change; then the picture is taken anyway.</summary>
    public TimeSpan MaxHold { get; set; } = TimeSpan.FromSeconds(1.5);
    /// <summary>Brightness of the patterns, 0..1.</summary>
    public float Brightness { get; set; } = 0.5f;
    /// <summary>One run through the patterns per entry, at <see cref="Brightness"/> times the entry (up to full brightness).
    /// Every pass loses some LEDs (too dim, or blurred into a neighbour) and not the same ones, so two find more than one.</summary>
    public IReadOnlyList<float> PassGains { get; set; } = [1f, 2f];
    /// <summary>LEDs seen in two passes must be within this many pixels of each other, or they are left out; an LED of a
    /// later pass that lands closer than this to a different LED of the first takes both out.</summary>
    public float PassAgreementPixels { get; set; } = 4;
    /// <summary>An LED only a later pass saw is taken if it lies within this many times the usual (median) distance between
    /// string neighbours from both of its neighbours.</summary>
    // The widest real neighbour distance measured so far was 1.52 x the median (curtain, one camera position).
    public float NeighbourFitFactor { get; set; } = 1.6f;
    /// <summary>An LED seen farther from its neighbours on the string than this many times the usual (median) distance
    /// between neighbours is left out: it is a reflection of a hidden LED.</summary>
    // ponytail: where a string really jumps (from one branch to another, more than 3 x the usual distance in the picture)
    // the two LEDs at the jump are left out too; treat jumps as segment ends if a real tree shows that.
    public float ChainOutlierFactor { get; set; } = 3;
    /// <summary>A pixel counts as changed when it differs by more than this many gray levels.</summary>
    public int PixelThreshold { get; set; } = 24;
    /// <summary>A pattern change counts as seen when this fraction of the lights' pixels changed against the last picture
    /// (a pattern switches about half of the lights).</summary>
    public double MinChangedFraction { get; set; } = 0.1;
    /// <summary>... and as complete when the latest two frames differ in at most this fraction of what changed.
    /// Caveat: pixels are compared in place. A hand-held camera that shakes by about the size of a light between two
    /// frames never gets below this; every picture then waits <see cref="MaxHold"/>, is counted as unseen, and the stop
    /// ends as a retake. Raise this (up to 1 = any frame after the change) or switch <see cref="WaitForChange"/> off.</summary>
    // ponytail: compare block sums instead of pixels if that shows on a phone.
    public double SettledFraction { get; set; } = 0.25;
    /// <summary>Camera movement (pixels at the image center, first to last picture) above which the stop is to be retaken.</summary>
    // ponytail: a guess; the decoder follows a moving camera frame by frame, tune on handheld footage.
    public float RetakeDriftPixels { get; set; } = 40;

    /// <summary>Runs the stop. The lights are switched off afterwards, also on failure or cancellation; the devices stay
    /// connected and the camera keeps running.</summary>
    /// <param name="devices">Connected devices by id.</param>
    /// <param name="camera">Running.</param>
    public async Task<StopResult> CaptureAsync(Installation inst, IReadOnlyDictionary<string, ILightDevice> devices, ICameraSource camera,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        var codes = CodeBook.Create(inst.Leds.Count);
        GrayImage? last = null;
        var captures = new List<StopCapture>();
        int unseen = 0;
        // Full frames only and no rate limit: the solid-color path may differ in brightness from real-time frames.
        var router = new FrameRouter(new Installation
        {
            Devices = [.. inst.Devices.Select(d => d with { Output = OutputMode.FramesOnly, Timing = null })], Leds = inst.Leds,
        }, devices);
        try
        {
            var frame = new Rgb[codes.Count];
            int shot = 0, shots = (codes.Bits + 3) * PassGains.Count, minChanged = 0;
            float gain = PassGains[0];
            bool[]? lights = null; // where the lights are in the picture, once known
            async Task Show(Func<int, bool> on)
            {
                var lit = Rgb.White * Math.Clamp(Brightness * gain, 0.02f, 1f);
                for (int i = 0; i < frame.Length; i++) frame[i] = on(i) ? lit : Rgb.Black;
                await router.SendAsync(frame, ct);
                await Task.WhenAll(router.Outputs.Values.Select(o => o.WhenIdleAsync()));
                if (router.Outputs.Values.FirstOrDefault(o => o.LastError != null) is { } failed)
                    throw new IOException($"Sending to the lights failed: {failed.LastError!.Message}", failed.LastError);
            }

            async Task<GrayImage> Shot(Func<int, bool> on)
            {
                progress?.Invoke($"Capturing {++shot}/{shots}…");
                await Show(on);
                GrayImage picture;
                if (lights == null) picture = await AfterHold(camera, Hold, ct);
                else
                {
                    (picture, bool seen) = await AfterChange(camera, last!, lights, minChanged, ct);
                    if (!seen)
                    {
                        // Perhaps the frame got lost on the way: once more (by way of dark, the same frame is not sent twice).
                        // The camera must show the dark first, and the pattern is then told from that: else the dark
                        // itself, which differs from the last picture too, would be taken for the pattern.
                        await Show(_ => false);
                        var (dark, _) = await AfterChange(camera, last!, lights, minChanged, ct);
                        await Show(on);
                        (picture, seen) = await AfterChange(camera, dark, lights, minChanged, ct);
                        if (!seen) unseen++;
                    }
                }
                if (last != null && (picture.Width != last.Width || picture.Height != last.Height))
                    throw new InvalidOperationException("The camera was turned during the capture. Hold it the same way until the stop is done, then take it again.");
                return last = picture;
            }

            progress?.Invoke("Lights on…");
            await Show(_ => true);
            await Task.Delay(Warmup, ct);
            camera.LockExposureAndWhiteBalance(); // best effort; a camera that cannot is used as it is

            foreach (float g in PassGains)
            {
                (gain, lights) = (g, null);
                var allOn = await Shot(_ => true);
                var allOff = await Shot(_ => false);
                if (WaitForChange)
                {
                    int lightPixels = FrameOps.ChangedPixels(allOn, allOff, PixelThreshold);
                    minChanged = (int)(lightPixels * MinChangedFraction);
                    if (minChanged > 0) lights = FrameOps.ChangedBlocks(allOn, allOff, PixelThreshold); // else nothing to watch: plain holds
                }
                var patterns = new GrayImage[codes.Bits];
                for (int bit = 0; bit < patterns.Length; bit++)
                {
                    var lit = codes.PatternFrame(bit);
                    patterns[bit] = await Shot(i => lit[i]);
                }
                captures.Add(new StopCapture(allOn, allOff, patterns, await Shot(_ => true)));
            }
        }
        finally
        {
            try { await router.StopAsync(turnOff: true); }
            catch (Exception e) { progress?.Invoke($"The lights could not be switched off: {e.Message}"); }
            try { camera.UnlockExposureAndWhiteBalance(); }
            catch (Exception e) { progress?.Invoke($"The camera could not be unlocked: {e.Message}"); }
        }

        progress?.Invoke("Decoding…");
        return await Task.Run(() =>
        {
            var passes = captures.ConvertAll(c =>
            {
                var diagnostics = new DecodeDiagnostics();
                return new StopPass(c, StopDecoder.Decode(c, codes, diagnostics), diagnostics);
            });
            var seen = passes[0].Observations;
            foreach (var pass in passes.Skip(1)) seen = Merge(seen, pass.Observations, PassAgreementPixels, inst.Leds, NeighbourFitFactor);
            var kept = DropChainOutliers(seen.ById, inst.Leds, ChainOutlierFactor);
            if (kept.Count < seen.ById.Count) progress?.Invoke($"Left out {seen.ById.Count - kept.Count} LEDs seen away from their neighbours (reflections).");
            if (unseen > 0) progress?.Invoke($"The camera did not show {unseen} pattern changes.");
            return new StopResult(passes, seen with { ById = kept }, unseen > 0 || !(seen.DriftPixels <= RetakeDriftPixels)) { UnseenChanges = unseen };
        }, ct);
    }

    /// <summary>Adds what <paramref name="b"/> saw to <paramref name="a"/>, in a's picture (the camera may have moved in
    /// between; the LEDs both saw tell how). Built to leave an LED out rather than place it wrongly:
    /// an LED both saw in different places is left out; one only b saw is taken only if b read its code without
    /// correction and it lies within <paramref name="fitFactor"/> times the median neighbour distance of both its string
    /// neighbours (of its one neighbour at a string end); if it lands within <paramref name="agreePx"/> of a different LED
    /// of a, both are left out (one blob cannot be two LEDs). If fewer than 80 % of the LEDs both saw agree, or fewer
    /// than 3, a is returned alone. The drift is the larger one.</summary>
    /// <param name="leds">Which LEDs are neighbours on a string; null = one string in id order.</param>
    public static StopObservations Merge(StopObservations a, StopObservations b, float agreePx, IReadOnlyList<Led>? leds = null, float fitFactor = 1.6f)
    {
        var alone = a with { DriftPixels = Math.Max(a.DriftPixels, b.DriftPixels) };
        var common = a.ById.Keys.Where(b.ById.ContainsKey).ToArray();
        if (common.Length < 3) return alone;

        // The LEDs both saw are known pairs. Fit on all, then on those that agree: an LED one pass saw at its reflection
        // must not pull the fit.
        int[] Agreeing(Similarity2D t) => [.. common.Where(id => Vector2.Distance(a.ById[id].Pixel, t.Apply(b.ById[id].Pixel)) <= agreePx)];
        var toA = Fit(common, a.ById, b.ById);
        var agreeing = Agreeing(toA);
        if (agreeing.Length >= 3)
        {
            toA = Fit(agreeing, a.ById, b.ById);
            agreeing = Agreeing(toA);
        }
        if (agreeing.Length < 3 || agreeing.Length < 0.8 * common.Length) return alone;

        var merged = a.ById.ToDictionary();
        foreach (int id in common.Except(agreeing)) merged.Remove(id);

        bool OnOneString(int i, int j) => i >= 0 && j >= 0 && (leds == null
            || (i < leds.Count && j < leds.Count && leds[i].Ref.DeviceId == leds[j].Ref.DeviceId && Math.Abs(leds[i].Ref.LocalIndex - leds[j].Ref.LocalIndex) == 1));
        var steps = a.ById.Keys.Where(i => a.ById.ContainsKey(i + 1) && OnOneString(i, i + 1))
            .Select(i => Vector2.Distance(a.ById[i].Pixel, a.ById[i + 1].Pixel)).Order().ToArray();
        var added = new List<int>();
        if (steps.Length >= 10) // else the usual distance is not known, and nothing new is taken
        {
            float reach = fitFactor * steps[steps.Length / 2];
            Vector2? At(int id) => merged.TryGetValue(id, out var o) ? o.Pixel : !a.ById.ContainsKey(id) && b.ById.TryGetValue(id, out o) ? toA.Apply(o.Pixel) : null;
            foreach (var (id, o) in b.ById.Where(o => !a.ById.ContainsKey(o.Key) && o.Value.Quality >= 1).ToArray())
            {
                var p = toA.Apply(o.Pixel);
                int[] neighbours = [.. new[] { id - 1, id + 1 }.Where(n => OnOneString(id, n))];
                if (neighbours.Length > 0 && neighbours.All(n => At(n) is { } q && Vector2.Distance(p, q) <= reach))
                {
                    merged[id] = o with { Pixel = p };
                    added.Add(id);
                }
            }
        }

        // One blob cannot be two LEDs: an LED taken from b that lands on a different LED of a proves one of the two wrong.
        // (Two LEDs of one pass this close are two blobs the decoder told apart, and stay.)
        foreach (int id in added)
            foreach (var (other, o) in a.ById)
                if (merged.ContainsKey(other) && merged.TryGetValue(id, out var mine) && Vector2.Distance(mine.Pixel, o.Pixel) <= agreePx)
                {
                    merged.Remove(id);
                    merged.Remove(other);
                }
        return alone with { ById = merged };
    }

    /// <summary>The least-squares similarity (turn, scale, shift) that takes these LEDs from b's picture to a's.</summary>
    private static Similarity2D Fit(int[] ids, IReadOnlyDictionary<int, Observation> a, IReadOnlyDictionary<int, Observation> b)
    {
        Vector2 from = Vector2.Zero, to = Vector2.Zero;
        foreach (int id in ids) (from, to) = (from + b[id].Pixel / ids.Length, to + a[id].Pixel / ids.Length);
        double dot = 0, cross = 0, norm = 0;
        foreach (int id in ids)
        {
            Vector2 p = b[id].Pixel - from, q = a[id].Pixel - to;
            dot += p.X * q.X + p.Y * q.Y;
            cross += p.X * q.Y - p.Y * q.X;
            norm += p.LengthSquared();
        }
        if (norm == 0) return Similarity2D.Identity with { Translation = to - from };
        var turn = new Similarity2D((float)(Math.Sqrt(dot * dot + cross * cross) / norm), (float)Math.Atan2(cross, dot), Vector2.Zero);
        return turn with { Translation = to - turn.Apply(from) };
    }

    /// <summary>Without the LEDs that sit more than <paramref name="factor"/> times the median neighbour distance from a
    /// neighbour on their string. Of such a pair the one that is also far from its other neighbour goes; if that does
    /// not tell, both go. Needs 10 neighbour pairs to know the usual distance; with fewer, nothing is left out.</summary>
    public static IReadOnlyDictionary<int, Observation> DropChainOutliers(IReadOnlyDictionary<int, Observation> byId, IReadOnlyList<Led> leds, float factor)
    {
        var pairs = byId.Keys.Where(i => i + 1 < leds.Count && byId.ContainsKey(i + 1) && leds[i].Ref.DeviceId == leds[i + 1].Ref.DeviceId
                                         && leds[i + 1].Ref.LocalIndex == leds[i].Ref.LocalIndex + 1)
            .Select(i => (Id: i, Distance: Vector2.Distance(byId[i].Pixel, byId[i + 1].Pixel))).OrderBy(p => p.Distance).ToArray();
        if (pairs.Length < 10) return byId;
        var far = pairs.Where(p => p.Distance > factor * pairs[pairs.Length / 2].Distance).Select(p => p.Id).ToArray();
        if (far.Length == 0) return byId;
        var both = far.Where(i => far.Contains(i - 1)).ToHashSet(); // far from both neighbours
        var drop = far.Where(i => !both.Contains(i) && !both.Contains(i + 1)).SelectMany(i => new[] { i, i + 1 }).Concat(both).ToHashSet();
        return byId.Where(o => !drop.Contains(o.Key)).ToDictionary();
    }

    private static async Task<GrayImage> AfterHold(ICameraSource camera, TimeSpan hold, CancellationToken ct)
    {
        await Task.Delay(hold, ct);
        await camera.NextFrameAsync(ct); // may have been exposed before the change
        return await camera.NextFrameAsync(ct);
    }

    /// <summary>The first frame that differs from the picture of the previous pattern and has stopped changing (a frame
    /// exposed across the switch, or a string that updates in sections, is not it); or, not having seen that, the frame
    /// at <see cref="MaxHold"/>.</summary>
    private async Task<(GrayImage Frame, bool Seen)> AfterChange(ICameraSource camera, GrayImage before, bool[] lights, int minChanged, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        var previous = await camera.NextFrameAsync(ct);
        while (true)
        {
            var frame = await camera.NextFrameAsync(ct);
            int changed = FrameOps.ChangedPixels(frame, before, PixelThreshold, lights);
            if (changed >= minChanged && FrameOps.ChangedPixels(frame, previous, PixelThreshold, lights) <= changed * SettledFraction) return (frame, true);
            if (Stopwatch.GetElapsedTime(start) >= MaxHold) return (frame, false);
            previous = frame;
        }
    }
}
