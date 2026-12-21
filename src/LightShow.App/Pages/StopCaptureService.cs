using System.Diagnostics;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>One run through the patterns.</summary>
public sealed record StopPass(StopCapture Capture, StopObservations Observations, DecodeDiagnostics Diagnostics);

/// <summary>What one camera stop gave.</summary>
/// <param name="Observations">All passes together, in the first pass's picture.</param>
/// <param name="Retake">The camera moved more than the threshold between the first and the last picture of a pass (or the
/// movement could not be measured): the stop should be taken again.</param>
public sealed record StopResult(IReadOnlyList<StopPass> Passes, StopObservations Observations, bool Retake);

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
    /// <summary>LEDs seen in two passes must be within this many pixels of each other, or they are left out.</summary>
    public float PassAgreementPixels { get; set; } = 4;
    /// <summary>An LED seen farther from its neighbours on the string than this many times the usual (median) distance
    /// between neighbours is left out: it is a reflection of a hidden LED.</summary>
    public float ChainOutlierFactor { get; set; } = 3;
    /// <summary>A pixel counts as changed when it differs by more than this many gray levels.</summary>
    public int PixelThreshold { get; set; } = 24;
    /// <summary>A pattern change counts as seen when this fraction of the lights' pixels changed against the last picture
    /// (a pattern switches about half of the lights).</summary>
    public double MinChangedFraction { get; set; } = 0.1;
    /// <summary>... and as complete when the latest two frames differ in at most this fraction of what changed.</summary>
    // ponytail: a hand-held camera that shakes by more than the lights' size never gets there and waits MaxHold per
    // picture; compare block sums instead of pixels if that shows on a phone.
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
                var picture = lights == null ? await AfterHold(camera, Hold, ct) : await AfterChange(camera, last!, lights, minChanged, ct);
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
            foreach (var pass in passes.Skip(1)) seen = Merge(seen, pass.Observations, PassAgreementPixels);
            var kept = DropChainOutliers(seen.ById, inst.Leds, ChainOutlierFactor);
            if (kept.Count < seen.ById.Count) progress?.Invoke($"Left out {seen.ById.Count - kept.Count} LEDs seen away from their neighbours (reflections).");
            return new StopResult(passes, seen with { ById = kept }, !(seen.DriftPixels <= RetakeDriftPixels));
        }, ct);
    }

    /// <summary>Adds what <paramref name="b"/> saw to <paramref name="a"/>, in a's picture (the camera may have moved in
    /// between; the LEDs both saw tell how). An LED both saw in different places is left out. If the two cannot be laid over
    /// each other, a is returned alone. The drift is the larger one.</summary>
    public static StopObservations Merge(StopObservations a, StopObservations b, float agreePx)
    {
        var common = a.ById.Keys.Where(b.ById.ContainsKey).ToArray();
        if (FrameAligner.Align([.. common.Select(id => a.ById[id].Pixel)], [.. common.Select(id => b.ById[id].Pixel)]) is not { } toA)
            return a with { DriftPixels = Math.Max(a.DriftPixels, b.DriftPixels) };
        var merged = a.ById.ToDictionary();
        foreach (var (id, o) in b.ById)
        {
            var p = toA.Apply(o.Pixel);
            if (!merged.TryGetValue(id, out var first)) merged[id] = o with { Pixel = p };
            else if (System.Numerics.Vector2.Distance(first.Pixel, p) > agreePx) merged.Remove(id);
        }
        return a with { ById = merged, DriftPixels = Math.Max(a.DriftPixels, b.DriftPixels) };
    }

    /// <summary>Without the LEDs that sit more than <paramref name="factor"/> times the median neighbour distance from a
    /// neighbour on their string. Of such a pair the one that is also far from its other neighbour goes; if that does
    /// not tell, both go. Needs 10 neighbour pairs to know the usual distance; with fewer, nothing is left out.</summary>
    public static IReadOnlyDictionary<int, Observation> DropChainOutliers(IReadOnlyDictionary<int, Observation> byId, IReadOnlyList<Led> leds, float factor)
    {
        var pairs = byId.Keys.Where(i => i + 1 < leds.Count && byId.ContainsKey(i + 1) && leds[i].Ref.DeviceId == leds[i + 1].Ref.DeviceId
                                         && leds[i + 1].Ref.LocalIndex == leds[i].Ref.LocalIndex + 1)
            .Select(i => (Id: i, Distance: System.Numerics.Vector2.Distance(byId[i].Pixel, byId[i + 1].Pixel))).OrderBy(p => p.Distance).ToArray();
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
    /// exposed across the switch, or a string that updates in sections, is not it), or the frame at <see cref="MaxHold"/>.</summary>
    private async Task<GrayImage> AfterChange(ICameraSource camera, GrayImage before, bool[] lights, int minChanged, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        var previous = await camera.NextFrameAsync(ct);
        while (true)
        {
            var frame = await camera.NextFrameAsync(ct);
            int changed = FrameOps.ChangedPixels(frame, before, PixelThreshold, lights);
            if (changed >= minChanged && FrameOps.ChangedPixels(frame, previous, PixelThreshold, lights) <= changed * SettledFraction) return frame;
            if (Stopwatch.GetElapsedTime(start) >= MaxHold) return frame;
            previous = frame;
        }
    }
}
