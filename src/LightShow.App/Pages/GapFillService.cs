using System.Collections.ObjectModel;
using System.Numerics;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>Where a gap pass put one LED.</summary>
/// <param name="Certain">Measured (wall: seen; tree: seen from two camera positions). False: seen from one position
/// only and put at its neighbours' distance, a guess.</param>
/// <param name="Sightings">Lines of sight it was placed from.</param>
public sealed record GapPlacement(Vector3 Position, bool Certain, int Sightings);

/// <param name="Placed">By LED index.</param>
/// <param name="Left">The gaps that stay: not seen, not clear which light it was, or not looked at any more.</param>
/// <param name="Aborted">Why the pass ended early (what was placed until then is good), else null.</param>
public sealed record GapFillResult(IReadOnlyDictionary<int, GapPlacement> Placed, IReadOnlyList<int> Left, string? Aborted)
{
    /// <summary>Why a gap stays, in a few words, for the gaps the pass looked at.</summary>
    public IReadOnlyDictionary<int, string> Why { get; init; } = new Dictionary<int, string>();
    /// <summary>Where the camera stood at the end of the pass; null if that could not be worked out.</summary>
    public CameraFix? Fix { get; init; }

    public string Summary
    {
        get
        {
            int certain = Placed.Values.Count(p => p.Certain), guessed = Placed.Count - certain;
            return $"{certain} LEDs placed" + (guessed > 0 ? $", {guessed} more seen from one side only (uncertain)" : "")
                   + (Left.Count > 0 ? $", {Left.Count} left" + (Why.Count > 0 ? $" ({string.Join(", ", Why.Values.GroupBy(w => w).Select(g => $"{g.Count()} {g.Key}"))})" : "") + ": place them by hand" : "") + "." + (Aborted is { } why ? " Stopped early: " + why : "");
        }
    }
}

/// <summary>Fills the gaps of a scan: every LED without a measured position is lit alone and looked for in the camera
/// picture. With one LED lit there is no code to misread; what is not clear is left for the user. The camera's place
/// is worked out from LEDs the scan did measure (<see cref="CameraFix"/>), and checked again after every few LEDs.</summary>
public sealed class GapFillService
{
    /// <summary>How long the lit string is shown before the camera is locked and the first picture taken.</summary>
    public TimeSpan Warmup { get; set; } = TimeSpan.FromSeconds(1.5);
    /// <summary>How long an LED is shown before its picture is taken (one more camera frame is skipped on top).</summary>
    public TimeSpan Hold { get; set; } = TimeSpan.FromMilliseconds(400);
    /// <summary>Brightness of the lit LED, 0..1.</summary>
    public float Brightness { get; set; } = 1;
    /// <summary>Known LEDs wanted as anchors on a wall.</summary>
    public int WallAnchors { get; set; } = 8;
    /// <summary>Known LEDs wanted as anchors on a tree.</summary>
    public int TreeAnchors { get; set; } = 12;
    /// <summary>Up to this many times the wanted number of known LEDs are tried until enough are seen: on a tree most
    /// are on the far side.</summary>
    public int AnchorTries { get; set; } = 5;
    /// <summary>An LED that is not clear at once is looked at this many times; a light counts when it is there again.</summary>
    public int Looks { get; set; } = 4;
    /// <summary>A light is there again within this many pixels.</summary>
    public float SameLightPixels { get; set; } = 3;
    /// <summary>The camera's place is checked after this many LEDs.</summary>
    public int BatchSize { get; set; } = 10;
    /// <summary>A second light in the picture at least this bright (fraction of the brightest) makes the LED unclear.</summary>
    public float AmbiguityRatio { get; set; } = 0.5f;
    /// <summary>A light within this many pixels of a placed LED (or of another gap's light) is not taken.</summary>
    public float ClaimPixels { get; set; } = 2;
    /// <summary>The anchors may move by this many pixels (median) between two checks before the LEDs in between are measured again.</summary>
    // ponytail: a guess for a camera on a stand; raise it if a real webcam's pictures jitter more.
    public float StablePixels { get; set; } = 1;
    /// <summary>Anchors are looked for within this many pixels of where they were; a camera that moved more ends the pass.</summary>
    public float MaxDriftPixels { get; set; } = 25;
    /// <summary>How often the camera may move a little before the pass gives up.</summary>
    public int MaxMoves { get; set; } = 3;
    /// <summary>A placed LED must lie within this many times the usual (median) distance between string neighbours, per
    /// step along the string, of the nearest placed LEDs before and after it: else it is the reflection of a hidden LED.</summary>
    public float NeighbourFitFactor { get; set; } = new StopCaptureService().NeighbourFitFactor;
    /// <summary>A single LED at full brightness may bloom far wider than the scan's patterns.</summary>
    public BlobOptions Blobs { get; set; } = new(MaxArea: 20000);

    /// <summary>From the second look on, a light this much brighter than the dark picture counts too (an LED that points
    /// away only glows), but only if it is there again.</summary>
    public byte FaintDelta { get; set; } = 20;

    /// <summary>How long the devices get to switch off when the first try at the end of a pass failed.</summary>
    public TimeSpan OffRetryLimit { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>Told which LED is looked for: how many were before it, of how many.</summary>
    public Action<int, int>? Looking { get; set; }

    private volatile bool _lightsMayBeOn;

    /// <summary>What to tell the user if a pass since the last call could not switch the lights off (twice); else "".</summary>
    public string TakeOffWarning()
    {
        bool on = _lightsMayBeOn;
        _lightsMayBeOn = false;
        return on ? " The lights may still be on: switch them off with Devices → Identify (it ends with off) or the command line's --off." : "";
    }

    private static bool IsPlaced(Led led) => led.Status is LedStatus.Measured or LedStatus.Manual;

    /// <summary>The LEDs a pass looks for: not seen by the scan (<see cref="LedStatus.Interpolated"/>), or placed by a
    /// guess from one side so far (<see cref="LedStatus.Uncertain"/> without observations).</summary>
    public static IReadOnlyList<int> Gaps(IReadOnlyList<Led> leds) =>
        [.. Enumerable.Range(0, leds.Count).Where(i => leds[i].Status == LedStatus.Interpolated || (leds[i].Status == LedStatus.Uncertain && leds[i].Observations == 0))];

    /// <summary>Puts what a pass found into the LED: Measured, or Uncertain for a guess (which a pass from another
    /// side picks up again).</summary>
    public static void Apply(Led led, GapPlacement p) => (led.Position, led.Status, led.Confidence, led.Observations) = p.Certain
        ? (p.Position, LedStatus.Measured, Math.Min(1f, 0.6f + 0.1f * Math.Min(p.Sightings, 4)), p.Sightings)
        : (p.Position, LedStatus.Uncertain, 0.4f, 0);

    /// <summary>The LEDs of <paramref name="ids"/> that lie farther than <paramref name="factor"/> times the median
    /// distance of measured string neighbours, per step along the string, from the nearest placed LED before or after
    /// them (<paramref name="at"/> may place more than the installation has). Needs 10 neighbour pairs to know the
    /// usual distance; with fewer, none.</summary>
    public static IReadOnlyList<int> AwayFromNeighbours(IReadOnlyList<Led> leds, IEnumerable<int> ids, float factor, Func<int, Vector3?>? at = null)
    {
        float[] steps = Steps(leds);
        if (steps.Length < 10) return [];
        float reach = factor * steps[steps.Length / 2];
        Vector3? At(int i) => at?.Invoke(i) ?? (IsPlaced(leds[i]) ? leds[i].Position : null);
        bool Fits(int id, int step)
        {
            for (int i = id + step; i >= 0 && i < leds.Count && leds[i].Ref.DeviceId == leds[id].Ref.DeviceId; i += step)
                if (At(i) is { } p) return Vector3.Distance(At(id)!.Value, p) <= reach * Math.Abs(i - id);
            return true; // nothing on that side to be far from
        }
        return [.. ids.Where(id => At(id) != null && !(Fits(id, -1) && Fits(id, 1)))];
    }

    /// <summary>The distances between measured string neighbours, shortest first.</summary>
    private static float[] Steps(IReadOnlyList<Led> leds) =>
        [.. Enumerable.Range(0, Math.Max(0, leds.Count - 1)).Where(i => leds[i].Ref.DeviceId == leds[i + 1].Ref.DeviceId && IsPlaced(leds[i]) && IsPlaced(leds[i + 1]))
            .Select(i => Vector3.Distance(leds[i].Position, leds[i + 1].Position)).Order()];

    /// <summary>There are enough measured string neighbours (10 pairs) for <see cref="AwayFromNeighbours"/> to know the usual distance.</summary>
    public static bool KnowsUsualDistance(IReadOnlyList<Led> leds) => Steps(leds).Length >= 10;

    /// <summary>Works out where the camera stands by flashing known LEDs, for placing an LED by a click. The lights are
    /// off afterwards.</summary>
    /// <exception cref="InvalidOperationException">Too few known LEDs are seen; the message says what to do.</exception>
    public async Task<CameraFix> LocateAsync(Installation inst, IReadOnlyDictionary<string, ILightDevice> devices, ICameraSource camera,
        Action<string>? progress = null, CancellationToken ct = default)
    {
        var pass = new Pass(this, inst, devices, camera, progress, ct);
        try
        {
            await pass.StartAsync();
            return pass.Fix;
        }
        finally { await pass.EndAsync(); }
    }

    /// <summary>Runs one pass from where the camera stands. The lights are off afterwards, also on failure or
    /// cancellation. The installation is not changed: <see cref="Apply"/> what comes back.</summary>
    /// <param name="inst">Scanned: LEDs, mode and (tree) calibration.</param>
    /// <param name="devices">Connected devices by id.</param>
    /// <param name="camera">Running.</param>
    /// <param name="rays">Lines of sight per LED from earlier passes at other camera positions (tree); this pass adds its own.</param>
    /// <param name="known">Where the camera stands, if that is known already or was lined up by hand: it is only
    /// checked, not worked out from the beginning.</param>
    /// <param name="keepOnCancel">Cancelling ends the pass early with what it placed so far instead of throwing.</param>
    public async Task<GapFillResult> FillAsync(Installation inst, IReadOnlyDictionary<string, ILightDevice> devices, ICameraSource camera,
        IDictionary<int, List<LedRay>> rays, Action<string>? progress = null, CancellationToken ct = default, CameraFix? known = null, bool keepOnCancel = false)
    {
        var gaps = Gaps(inst.Leds);
        var placed = new Dictionary<int, GapPlacement>();
        var seen = new List<(int Led, Vector2 Pixel)>(); // this pass, to catch one light taken for two LEDs
        var added = new HashSet<int>();                  // LEDs whose last line of sight is this pass's
        var why = new Dictionary<int, string>();
        string? aborted = null;
        int done = 0;
        if (gaps.Count == 0) return new GapFillResult(placed, [], null);

        var pass = new Pass(this, inst, devices, camera, progress, ct);
        try
        {
            await pass.StartAsync(known);
            for (int moves = 0; done < gaps.Count;)
            {
                int[] batch = [.. gaps.Skip(done).Take(BatchSize)];
                var (found, unclear, dark) = await pass.LookAsync(batch, i =>
                {
                    progress?.Invoke($"Looking for LED {done + i + 1} of {gaps.Count}…");
                    Looking?.Invoke(done + i, gaps.Count);
                });
                foreach (int led in batch.Where(led => !found.ContainsKey(led))) why[led] = unclear.Contains(led) ? "not clear which light" : "not seen";

                float drift = await pass.DriftAsync(dark);
                if (!(drift <= MaxDriftPixels))
                {
                    aborted = "The camera moved, or something covers the lights. Put it back (or leave it where it is now), hold it still and fill the gaps again.";
                    break;
                }
                if (drift > StablePixels)
                {
                    if (++moves > MaxMoves)
                    {
                        aborted = "The camera does not stay still. Lean it on something and fill the gaps again.";
                        break;
                    }
                    progress?.Invoke("The camera moved a little: looking again…");
                    await pass.LocateAsync(pass.Fix.Agreeing);
                    continue; // these LEDs once more, from where the camera is now
                }

                // On a wall strands cross, and two LEDs do show in one place; what is a reflection is told by the neighbours below.
                float claim = pass.Fix.IsWall && KnowsUsualDistance(inst.Leds) ? -1 : ClaimPixels;
                foreach (var (led, pixel) in found)
                {
                    // Else one light cannot be two LEDs: not a placed one and this gap, not two gaps.
                    // ponytail: every placed LED counts, on a tree also those on the far side, whose pixel means nothing
                    // (a few gaps in a hundred are refused for it). Skip LEDs facing away once normals are known.
                    bool taken = Enumerable.Range(0, inst.Leds.Count).Any(i => i != led && IsPlaced(inst.Leds[i])
                        && pass.Fix.PixelOf(inst.Leds[i].Position) is { } p && Vector2.Distance(p, pixel) <= claim);
                    foreach (var other in seen.Where(s => Vector2.Distance(s.Pixel, pixel) <= claim).ToArray())
                    {
                        taken = true;
                        placed.Remove(other.Led);
                        if (added.Remove(other.Led)) rays[other.Led].RemoveAt(rays[other.Led].Count - 1); // also if it was not placed by it
                        why[other.Led] = "on another LED's light";
                    }
                    seen.Add((led, pixel));
                    why[led] = taken ? "on another LED's light" : "no measured neighbour";
                    if (taken) continue;
                    if (!rays.TryGetValue(led, out var lines)) rays[led] = lines = [];
                    lines.Add(pass.Fix.Ray(pixel));
                    added.Add(led);
                    if (LedPlacer.Place(inst.Leds, led, lines, pass.Fix.IsWall) is var (position, certain))
                        (placed[led], _) = (new GapPlacement(position, certain, lines.Count), why.Remove(led));
                    else if (LedPlacer.Disagree(lines))
                    {
                        // Which sighting was of another light is not known: this pass's is kept for a pass from another side.
                        lines.RemoveRange(0, lines.Count - 1);
                        why[led] = "sightings do not agree";
                    }
                }
                done += batch.Length;
            }
        }
        // The camera's place could not be worked out, or the lights or the camera stopped answering: what was placed
        // until then is good. (A cancellation is neither.)
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException) { aborted = e.Message; }
        catch (OperationCanceledException) when (keepOnCancel) { aborted = "Stopped."; }
        finally { await pass.EndAsync(); }

        foreach (int led in AwayFromNeighbours(inst.Leds, placed.Where(p => p.Value.Certain).Select(p => p.Key).ToArray(), NeighbourFitFactor,
                     i => placed.TryGetValue(i, out var p) && p.Certain ? p.Position : null))
        {
            placed.Remove(led);
            if (added.Remove(led)) rays[led].RemoveAt(rays[led].Count - 1);
            why[led] = "away from their neighbours";
        }
        return new GapFillResult(placed, [.. gaps.Where(g => !placed.ContainsKey(g))], aborted) { Why = why, Fix = pass.Fix };
    }

    /// <summary>Up to <paramref name="count"/> placed LEDs spread over the installation: the one farthest from the
    /// middle, then always the one farthest from those taken.</summary>
    private static int[] Spread(IReadOnlyList<Led> leds, int count)
    {
        int[] known = [.. Enumerable.Range(0, leds.Count).Where(i => leds[i].Status == LedStatus.Measured)];
        if (known.Length < count) known = [.. Enumerable.Range(0, leds.Count).Where(i => IsPlaced(leds[i]))];
        if (known.Length <= count) return known;
        var middle = known.Aggregate(Vector3.Zero, (sum, i) => sum + leds[i].Position) / known.Length;
        var taken = new List<int> { known.MaxBy(i => Vector3.Distance(leds[i].Position, middle)) };
        while (taken.Count < count)
            taken.Add(known.MaxBy(i => taken.Min(t => Vector3.Distance(leds[i].Position, leds[t].Position))));
        return [.. taken];
    }

    /// <summary>The lights and the camera for one pass, and where the camera stands.</summary>
    private sealed class Pass(GapFillService s, Installation inst, IReadOnlyDictionary<string, ILightDevice> devices, ICameraSource camera,
        Action<string>? progress, CancellationToken ct)
    {
        // Full frames only and no rate limit, as for a scan stop.
        private readonly FrameRouter _router = new(new Installation
        {
            Devices = [.. inst.Devices.Select(d => d with { Output = OutputMode.FramesOnly, Timing = null })], Leds = inst.Leds,
        }, devices);
        private readonly Rgb[] _frame = new Rgb[inst.Leds.Count];
        private Dictionary<int, Vector2> _together = []; // the anchors as they look when all are lit at once
        private (int Width, int Height)? _size;
        private bool _unchecked; // lined up by hand, and too few known LEDs are seen to watch whether the camera moves

        public CameraFix Fix { get; private set; } = null!;

        /// <summary>Checks a place that is known already (moved a little, or lined up roughly by hand) by lighting known
        /// LEDs together, and works it out again from where they are. False if that does not do.</summary>
        private async Task<bool> CheckAsync(CameraFix known, IReadOnlyList<int> anchors)
        {
            var dark = await ShotAsync(_ => false);
            _together = await TogetherAsync(dark, anchors.Select(i => (Led: i, Pixel: known.PixelOf(inst.Leds[i].Position)))
                .Where(a => a.Pixel is { } p && p.X >= 0 && p.Y >= 0 && p.X < dark.Width && p.Y < dark.Height).ToDictionary(a => a.Led, a => a.Pixel!.Value));
            if (CameraFix.From(inst.Leds, inst.Mode, inst.Calibration, _together, dark.Width, dark.Height, out string _) is { } fix) Fix = fix;
            else if (known.IsByHand) (Fix, _unchecked) = (known, true); // the user says so
            else return false;
            return true;
        }

        public async Task StartAsync(CameraFix? known = null)
        {
            int wanted = inst.Mode == ScanMode.Wall2D ? s.WallAnchors : s.TreeAnchors;
            int[] candidates = Spread(inst.Leds, wanted * s.AnchorTries);
            if (candidates.Length < CameraFix.MinLeds(inst.Mode) && known is not { IsByHand: true })
                throw new InvalidOperationException("Too few LEDs have a measured position to tell where the camera stands. Scan the installation first.");
            progress?.Invoke("Lights on…");
            await ShowAsync(candidates.Take(wanted).Contains);
            await Task.Delay(s.Warmup, ct);
            camera.LockExposureAndWhiteBalance(); // best effort
            if (known == null || !await CheckAsync(known, [.. candidates.Take(2 * wanted)])) await LocateAsync(candidates, wanted);
        }

        /// <summary>Lights off (never throws), camera unlocked. A switch-off that fails is tried once more with more
        /// patience; if that fails too, <see cref="TakeOffWarning"/> says so. A device still inside a send that would
        /// not end is not called again (the two calls would overlap); that is said as well.</summary>
        public async Task EndAsync()
        {
            try { await _router.StopAsync(turnOff: true); }
            catch (Exception stop)
            {
                bool Hung(string id) => _router.Outputs.TryGetValue(id, out var output) && output.Abandoned;
                try
                {
                    using var timeout = new CancellationTokenSource(s.OffRetryLimit);
                    await Task.WhenAll(devices.Where(d => !Hung(d.Key)).Select(d => d.Value.SetOffAsync(timeout.Token))).WaitAsync(s.OffRetryLimit); // also for a device that ignores the token
                    if (devices.Keys.Where(Hung).ToArray() is { Length: > 0 } hung)
                        throw new TimeoutException(string.Join(" ", hung.Select(id => $"'{id}' did not stop sending in time; its lights may still be on.")), stop);
                }
                catch (Exception e)
                {
                    s._lightsMayBeOn = true;
                    progress?.Invoke($"The lights could not be switched off: {e.Message}");
                }
            }
            try { camera.UnlockExposureAndWhiteBalance(); }
            catch (Exception e) { progress?.Invoke($"The camera could not be unlocked: {e.Message}"); }
        }

        private async Task ShowAsync(Func<int, bool> on)
        {
            var lit = Rgb.White * Math.Clamp(s.Brightness, 0.02f, 1f);
            for (int i = 0; i < _frame.Length; i++) _frame[i] = on(i) ? lit : Rgb.Black;
            await _router.SendAsync(_frame, ct);
            await Task.WhenAll(_router.Outputs.Values.Select(o => o.WhenIdleAsync())).WaitAsync(ct); // a send that hangs must not make the pass deaf to Cancel
            if (_router.Outputs.Values.FirstOrDefault(o => o.LastError != null) is { } failed)
                throw new IOException($"Sending to the lights failed: {failed.LastError!.Message}", failed.LastError);
        }

        public async Task<GrayImage> ShotAsync(Func<int, bool> on)
        {
            await ShowAsync(on);
            var picture = await StopCaptureService.AfterHold(camera, s.Hold, ct);
            if ((_size ??= (picture.Width, picture.Height)) != (picture.Width, picture.Height))
                throw new IOException("The camera was turned. Hold it the same way until the pass is done, then run it again.");
            return picture;
        }

        // Off the caller's (UI) thread: a picture takes a few milliseconds to search, hundreds of times a pass.
        private Task<List<Blob>> Lights(GrayImage lit, GrayImage dark) =>
            Task.Run(() => BlobDetector.Detect(lit, dark, s.Blobs).OrderByDescending(b => b.Flux).ToList(), ct);

        /// <summary>Lights these LEDs one after the other and finds each. Other things change in a picture too, and
        /// often more than one small LED does: somebody moves, a screen flickers, the picture drifts by a pixel along the
        /// edges of something bright. So an LED's picture is compared with the ones right before and after it, in which
        /// it is dark; and unless it then is the only light, it is looked at again, and only what is there again counts.</summary>
        /// <param name="looking">Told the place in <paramref name="leds"/> of the one that is lit next.</param>
        /// <returns>Where they show, those that show more than one light, and a dark picture taken last.</returns>
        public async Task<(Dictionary<int, Vector2> Found, HashSet<int> Unclear, GrayImage Dark)> LookAsync(IReadOnlyList<int> leds, Action<int>? looking = null)
        {
            var found = new Dictionary<int, Vector2>();
            var looks = leds.ToDictionary(l => l, _ => new List<List<Blob>>());
            var before = await ShotAsync(_ => false);
            for (int look = 0; look < s.Looks && found.Count < leds.Count; look++)
            {
                int[] open = [.. leds.Where(l => !found.ContainsKey(l) && (look < 2 || looks[l].Any(lights => lights.Count > 0)))]; // dark twice: hidden
                GrayImage? lit = null;
                var options = look == 0 ? s.Blobs : s.Blobs with { MinDelta = Math.Min(s.FaintDelta, s.Blobs.MinDelta) };
                for (int i = 0; i < open.Length; i++)
                {
                    int led = open[i], next = look == 0 && i + 1 < open.Length ? open[i + 1] : -1; // first the next LED's picture serves as the dark one
                    if (look == 0) looking?.Invoke(i);
                    lit ??= await ShotAsync(l => l == led);
                    var after = await ShotAsync(l => l == next);
                    var (a, b, c) = (before, lit, after);
                    looks[led].Add(await Task.Run(() => BlobDetector.Detect(b, Brightest(a, c), options).OrderByDescending(x => x.Flux).ToList(), ct));
                    if (Clear(looks[led]) is { } pixel) found[led] = pixel;
                    (before, lit) = next < 0 ? (after, null) : (lit, after);
                }
            }
            return (found, [.. leds.Where(l => !found.ContainsKey(l) && looks[l].Any(lights => lights.Count > 0))], before);
        }

        /// <summary>The LED's light, if the looks at it so far make clear which one it is.</summary>
        private Vector2? Clear(List<List<Blob>> looks)
        {
            var last = looks[^1];
            var earlier = looks[..^1];
            if (earlier.All(l => l.Count == 0)) return last.Count == 1 && last[0].Peak >= s.Blobs.MinDelta ? last[0].Center : null; // the first look, or frames that got lost before
            var again = last.Where(l => earlier.Any(e => e.Any(x => Vector2.Distance(x.Center, l.Center) <= s.SameLightPixels))).ToArray();
            return again.Length == 0 || (again.Length > 1 && again[1].Flux >= s.AmbiguityRatio * again[0].Flux) ? null : again[0].Center;
        }

        /// <summary>The brighter of both pictures at every pixel or one next to it, so that an edge may shift by one.</summary>
        private static GrayImage Brightest(GrayImage a, GrayImage b)
        {
            int w = a.Width, h = a.Height;
            byte[] both = new byte[w * h], wide = new byte[w * h], result = new byte[w * h];
            for (int i = 0; i < both.Length; i++) both[i] = Math.Max(a.Pixels[i], b.Pixels[i]);
            for (int y = 0; y < h; y++)
                for (int x = 0, i = y * w; x < w; x++, i++) wide[i] = Math.Max(both[i], Math.Max(x > 0 ? both[i - 1] : (byte)0, x + 1 < w ? both[i + 1] : (byte)0));
            for (int i = 0; i < wide.Length; i++) result[i] = Math.Max(wide[i], Math.Max(i >= w ? wide[i - w] : (byte)0, i + w < wide.Length ? wide[i + w] : (byte)0));
            return new GrayImage(w, h, result);
        }

        /// <summary>Works out where the camera stands from these known LEDs, lit one after the other until
        /// <paramref name="enough"/> of them are seen.</summary>
        /// <exception cref="InvalidOperationException">Too few of them are seen where they should be.</exception>
        public async Task LocateAsync(IReadOnlyList<int> candidates, int enough = int.MaxValue)
        {
            GrayImage? dark = null;
            var seen = new Dictionary<int, Vector2>();
            for (int tried = 0; dark == null || (tried < candidates.Count && seen.Count < enough);)
            {
                progress?.Invoke($"Finding the camera's place: {seen.Count} known LEDs seen…");
                int[] some = [.. candidates.Skip(tried).Take(Math.Min(s.BatchSize, enough - seen.Count))];
                (var found, _, dark) = await LookAsync(some);
                foreach (var (led, pixel) in found) seen[led] = pixel;
                tried += some.Length;
            }
            Fix = await Task.Run(() => CameraFix.From(inst.Leds, inst.Mode, inst.Calibration, seen, dark.Width, dark.Height, out string error)
                                       ?? throw new InvalidOperationException(error), ct);
            _together = await TogetherAsync(dark, Fix.Agreeing.ToDictionary(i => i, i => seen[i]));
            if (_together.Count < CameraFix.MinLeds(inst.Mode))
                throw new InvalidOperationException("The known LEDs cannot be told apart when they are lit together. Move the camera closer and try again.");
        }

        /// <summary>Lights the anchors together and finds each near where it is expected. An anchor that is not there,
        /// or whose light is also the nearest one to another anchor, is left out.</summary>
        // ponytail: nearest light within MaxDriftPixels; a camera that moves farther between two checks ends the pass
        // instead of being followed. Match the whole pattern (FrameAligner) if that is too strict for a hand-held phone.
        private async Task<Dictionary<int, Vector2>> TogetherAsync(GrayImage dark, IReadOnlyDictionary<int, Vector2> expected)
        {
            var lights = await Lights(await ShotAsync(expected.ContainsKey), dark);
            var nearest = expected.Select(e => (Led: e.Key, Light: lights.Where(l => Vector2.Distance(l.Center, e.Value) <= s.MaxDriftPixels)
                .MinBy(l => Vector2.Distance(l.Center, e.Value)))).Where(n => n.Light != null).ToArray();
            return nearest.GroupBy(n => n.Light).Where(g => g.Count() == 1).ToDictionary(g => g.Single().Led, g => g.Key!.Center);
        }

        /// <summary>How far (pixels, median) the anchors moved since the camera's place was worked out; infinite if
        /// fewer than half of them are still found.</summary>
        public async Task<float> DriftAsync(GrayImage dark)
        {
            if (_unchecked) return 0;
            var now = await TogetherAsync(dark, _together);
            if (now.Count < CameraFix.MinLeds(inst.Mode) || 2 * now.Count < _together.Count) return float.PositiveInfinity;
            float[] moved = [.. now.Select(n => Vector2.Distance(n.Value, _together[n.Key])).Order()];
            return moved[moved.Length / 2];
        }
    }

    /// <summary>The exposure a camera started outside the scan screen gets, in the camera's steps: that screen's default.
    /// A dark picture in which only the lights stand out.</summary>
    public const int DarkExposure = -8;

    /// <summary>Starts the camera if it is not running: fills <paramref name="cameras"/> on first use, takes the one at
    /// <paramref name="index"/>, waits for its first picture and makes the picture dark.</summary>
    /// <returns>True if it was started here (and is the caller's to stop).</returns>
    /// <exception cref="InvalidOperationException">No camera, or it delivers no pictures.</exception>
    public static async Task<bool> StartCameraAsync(ICameraSource? camera, ObservableCollection<string> cameras, int index, TimeSpan limit, CancellationToken ct)
    {
        if (camera == null) throw new InvalidOperationException("This build has no camera support.");
        if (camera.IsRunning) return false;
        if (cameras.Count == 0)
            foreach (string name in camera.ListCameras()) cameras.Add(name);
        if (cameras.Count == 0) throw new InvalidOperationException("No camera found.");
        index = Math.Clamp(index, 0, cameras.Count - 1);
        await camera.OpenAsync(index, limit, ct);
        if (camera.ExposureRange is var (min, max)) camera.SetExposure(Math.Clamp(DarkExposure, min, max));
        return true;
    }
}
