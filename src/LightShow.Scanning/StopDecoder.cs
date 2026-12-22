using System.Numerics;

namespace LightShow.Scanning;

/// <summary>Why a blob of the all-on frame did not become an LED observation (the first guard that dropped it).</summary>
public enum DropReason { None, Dim, Edge, Suspect, PixelCheck, Undecodable, Duplicate }

/// <summary>What <see cref="StopDecoder.Decode"/> saw on the way, for tuning on real footage.</summary>
public sealed class DecodeDiagnostics
{
    /// <summary>Blobs in AllOnStart and AllOnEnd (each minus AllOff).</summary>
    public int ReferenceBlobs, EndBlobs;
    public int Decoded;
    public float DriftPixels;
    /// <summary>The pattern frame that could not be aligned or has another size than AllOff (nothing is decoded then), or -1.
    /// The number of pattern frames when it is AllOnEnd that has another size; -1 also when AllOnStart has.</summary>
    public int UnalignedFrame = -1;
    public int[] PatternBlobs = [];
    /// <summary>Pattern-frame blobs that caused <see cref="DropReason.Suspect"/> drops: no reference blob within reach,
    /// a second blob on the same reference blob, brightness outside the allowed ratio to the all-on frame.</summary>
    public int UnmatchedBlobs, DoubleBlobs, FluxMismatches;
    /// <summary>Flux ratio (pattern / all-on) of every matched pattern blob, sorted: 5 %, 25 %, 50 %, 75 %, 95 % points.</summary>
    public float[] FluxRatioPercentiles = [];
    public Dictionary<DropReason, int> Dropped = [];
    /// <summary>Per reference blob.</summary>
    public DropReason[] Reasons = [];
    public Vector2[] Centers = [];
    /// <summary>Per reference blob: brightest (lit − dark) pixel and pixel count.</summary>
    public float[] Peaks = [], Areas = [];
}

/// <summary>Turns the frames of one stop into LED id → pixel. Built to drop an LED rather than risk a wrong id.</summary>
public static class StopDecoder
{
    private const float MatchPx = 3;
    private const int MinBlobsToAlign = 3;      // fewer lit blobs cannot be aligned
    private const float StillDriftPx = 2;       // ... and are taken as unmoved only if the whole stop held this still

    // Safety guards; tune on real footage. All of them only ever drop LEDs.
    private const float SuspectPx = 6;     // an oddity in a pattern frame disqualifies every LED this close to it
    private const float EdgeMarginPx = 4;  // an LED must be this far inside every frame
    private const float FaintFluxRatio = 0.3f; // ... unless the oddity has less than this fraction of the LED's all-on brightness
    private const float MinFluxRatio = 0.6f, MaxFluxRatio = 1.6f; // lit blob brightness relative to the all-on frame
    private const float MinPeakFactor = 2; // reference peak ≥ this × threshold, so "lit" never hovers at the threshold
    private const float LitFraction = 0.5f; // the pixel under an LED counts as lit above this fraction of its reference peak

    /// <summary>
    /// <see cref="Observation.Pixel"/> is in AllOnStart coordinates; <see cref="Observation.Quality"/> is 1
    /// for an exact code match and 0.5 if one bit had to be corrected.
    /// <see cref="StopObservations.DriftPixels"/> is how far the image center moved between AllOnStart and
    /// AllOnEnd, or +∞ if that could not be measured (fewer than 3 blobs, or no alignment).
    /// <para>
    /// An LED is dropped when its blob is dim, near the image edge in any frame, changes brightness between
    /// frames (two LEDs merged into one blob blink with the OR of their codes), sits within 6 px of a
    /// pattern-frame blob that fits no reference blob, when the pixel under it disagrees with the blob
    /// matching about lit / unlit, when its bits are more than one bit from every code,
    /// or when another blob decodes to the same id. If a pattern frame cannot be aligned, nothing is returned;
    /// a frame with fewer than 3 blobs counts as aligned only if the drift is under 2 px.
    /// </para>
    /// <para>
    /// The size of every frame is checked against AllOff before anything is looked at. If one differs (a camera that
    /// changed its resolution during the stop), nothing is returned and the drift is +∞.
    /// <see cref="DecodeDiagnostics.UnalignedFrame"/> is then that frame's index for a pattern frame, the number of
    /// pattern frames for AllOnEnd, and stays -1 for AllOnStart.
    /// </para>
    /// </summary>
    public static StopObservations Decode(StopCapture c, CodeBook codes, DecodeDiagnostics? diagnostics = null)
    {
        var d = diagnostics ?? new DecodeDiagnostics();
        var ratios = new List<float>();
        if (c.PatternFrames.Count != codes.Bits)
            throw new ArgumentException($"Expected {codes.Bits} pattern frames, got {c.PatternFrames.Count}.", nameof(c));
        int w = c.AllOnStart.Width, h = c.AllOnStart.Height;
        bool Inside(Vector2 p) => p.X >= EdgeMarginPx && p.Y >= EdgeMarginPx && p.X <= w - 1 - EdgeMarginPx && p.Y <= h - 1 - EdgeMarginPx;

        for (var frame = -1; frame <= c.PatternFrames.Count; frame++)
        {
            var image = frame < 0 ? c.AllOnStart : frame < c.PatternFrames.Count ? c.PatternFrames[frame] : c.AllOnEnd;
            if (image.Width == c.AllOff.Width && image.Height == c.AllOff.Height) continue;
            d.UnalignedFrame = frame; // -1, as when all went well, for AllOnStart
            return new StopObservations(w, h, new Dictionary<int, Observation>(), float.PositiveInfinity);
        }

        var options = new BlobOptions();
        var reference = BlobDetector.Detect(c.AllOnStart, c.AllOff, options);
        var centers = reference.Select(b => b.Center).ToArray();
        var grid = new PointGrid(centers);

        var drift = float.PositiveInfinity;
        var end = BlobDetector.Detect(c.AllOnEnd, c.AllOff, options);
        if (end.Count >= MinBlobsToAlign && FrameAligner.Align(centers, end.Select(b => b.Center).ToArray()) is { } toStart)
        {
            var center = new Vector2(w / 2f, h / 2f);
            drift = Vector2.Distance(toStart.Apply(center), center);
        }
        var none = new StopObservations(w, h, new Dictionary<int, Observation>(), drift);
        (d.ReferenceBlobs, d.EndBlobs, d.DriftPixels, d.Centers, d.PatternBlobs) = (reference.Count, end.Count, drift, centers, new int[codes.Bits]);
        (d.Peaks, d.Areas) = ([.. reference.Select(b => b.Peak)], [.. reference.Select(b => b.Area)]);
        var reasons = d.Reasons = new DropReason[reference.Count];

        var bits = new bool[reference.Count][];
        var rejected = new bool[reference.Count];
        var doubted = new bool[reference.Count]; // something faint and odd was near: no bit correction for this one
        for (var i = 0; i < bits.Length; i++)
        {
            bits[i] = new bool[codes.Bits];
            if (reference[i].Peak < MinPeakFactor * options.MinDelta) Drop(i, DropReason.Dim);
            else if (!Inside(centers[i])) Drop(i, DropReason.Edge);
        }

        void Drop(int i, DropReason why)
        {
            rejected[i] = true;
            if (reasons[i] == DropReason.None) reasons[i] = why;
        }

        var near = new List<int>();
        for (var bit = 0; bit < codes.Bits; bit++)
        {
            var blobs = BlobDetector.Detect(c.PatternFrames[bit], c.AllOff, options);
            // ponytail: one unalignable frame discards the stop; treat its bit as an erasure if that costs too many stops.
            var aligned = blobs.Count >= MinBlobsToAlign ? FrameAligner.Align(centers, blobs.Select(b => b.Center).ToArray())
                : drift < StillDriftPx ? Similarity2D.Identity
                : null;
            d.PatternBlobs[bit] = blobs.Count;
            if (aligned is not { } toReference)
            {
                d.UnalignedFrame = bit;
                return none;
            }

            var toFrame = toReference.Inverse();
            var inFrame = Array.ConvertAll(centers, toFrame.Apply);
            for (var i = 0; i < centers.Length; i++)
                if (!Inside(inFrame[i])) Drop(i, DropReason.Edge);

            foreach (var blob in blobs)
            {
                var p = toReference.Apply(blob.Center);
                var i = grid.Nearest(p, MatchPx);
                if (i >= 0) ratios.Add(blob.Flux / reference[i].Flux);
                if (i >= 0 && !bits[i][bit] && blob.Flux / reference[i].Flux is >= MinFluxRatio and <= MaxFluxRatio)
                {
                    bits[i][bit] = true;
                    continue;
                }
                // No reference blob here, a second blob on the same one, or the wrong brightness: not this LED's bit,
                // and whatever is near may be part of it (two LEDs in one blob blink with the OR of their codes).
                if (i < 0) d.UnmatchedBlobs++;
                else
                {
                    if (bits[i][bit]) d.DoubleBlobs++;
                    else d.FluxMismatches++;
                    Drop(i, DropReason.Suspect);
                }
                grid.Within(p, SuspectPx, near);
                foreach (var j in near)
                    if (blob.Flux >= FaintFluxRatio * reference[j].Flux) Drop(j, DropReason.Suspect);
                    else doubted[j] = true; // too faint to be (part of) this LED: a reflection or a glint beside it
            }

            // Second opinion: the pixel under each LED must agree with the blob matching. It does not when
            // a neighbour's blob swallowed this LED or was mistaken for it.
            var (lit, dark) = (c.PatternFrames[bit], c.AllOff);
            for (var i = 0; i < centers.Length; i++)
            {
                if (rejected[i]) continue;
                int x = (int)MathF.Round(inFrame[i].X), y = (int)MathF.Round(inFrame[i].Y);
                if (lit[x, y] - dark[x, y] >= LitFraction * reference[i].Peak != bits[i][bit]) Drop(i, DropReason.PixelCheck);
            }
        }

        var byId = new Dictionary<int, Observation>();
        var duplicates = new HashSet<int>();
        for (var i = 0; i < bits.Length; i++)
        {
            if (rejected[i]) continue;
            if (codes.Decode(bits[i]) is not { } id)
            {
                reasons[i] = DropReason.Undecodable;
                continue;
            }
            var corrected = false;
            for (var bit = 0; bit < codes.Bits; bit++) corrected |= bits[i][bit] != codes.IsOn(id, bit);
            if (corrected && doubted[i])
            {
                reasons[i] = DropReason.Suspect;
                continue;
            }
            if (!byId.TryAdd(id, new Observation(centers[i], corrected ? 0.5f : 1f))) duplicates.Add(id);
        }
        foreach (var id in duplicates) byId.Remove(id);

        d.Decoded = byId.Count;
        d.Dropped = reasons.Where(r => r != DropReason.None).GroupBy(r => r).ToDictionary(g => g.Key, g => g.Count());
        if (duplicates.Count > 0) d.Dropped[DropReason.Duplicate] = duplicates.Count;
        ratios.Sort();
        d.FluxRatioPercentiles = ratios.Count == 0 ? [] : [.. new[] { 0.05, 0.25, 0.5, 0.75, 0.95 }.Select(q => ratios[(int)(q * (ratios.Count - 1))])];
        return new StopObservations(w, h, byId, drift);
    }
}
