using System.Numerics;

namespace LightShow.Scanning;

/// <summary>Turns the frames of one stop into LED id → pixel. Built to drop an LED rather than risk a wrong id.</summary>
public static class StopDecoder
{
    private const float MatchPx = 3;
    private const int MinBlobsToAlign = 3;      // fewer lit blobs cannot be aligned
    private const float StillDriftPx = 2;       // ... and are taken as unmoved only if the whole stop held this still

    // Safety guards; tune on real footage. All of them only ever drop LEDs.
    private const float SuspectPx = 6;     // an oddity in a pattern frame disqualifies every LED this close to it
    private const float EdgeMarginPx = 4;  // an LED must be this far inside every frame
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
    /// </summary>
    public static StopObservations Decode(StopCapture c, CodeBook codes)
    {
        if (c.PatternFrames.Count != codes.Bits)
            throw new ArgumentException($"Expected {codes.Bits} pattern frames, got {c.PatternFrames.Count}.", nameof(c));
        int w = c.AllOnStart.Width, h = c.AllOnStart.Height;
        bool Inside(Vector2 p) => p.X >= EdgeMarginPx && p.Y >= EdgeMarginPx && p.X <= w - 1 - EdgeMarginPx && p.Y <= h - 1 - EdgeMarginPx;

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

        var bits = new bool[reference.Count][];
        var rejected = new bool[reference.Count];
        for (var i = 0; i < bits.Length; i++)
        {
            bits[i] = new bool[codes.Bits];
            rejected[i] = reference[i].Peak < MinPeakFactor * options.MinDelta || !Inside(centers[i]);
        }

        var near = new List<int>();
        for (var bit = 0; bit < codes.Bits; bit++)
        {
            var blobs = BlobDetector.Detect(c.PatternFrames[bit], c.AllOff, options);
            // ponytail: one unalignable frame discards the stop; treat its bit as an erasure if that costs too many stops.
            var aligned = blobs.Count >= MinBlobsToAlign ? FrameAligner.Align(centers, blobs.Select(b => b.Center).ToArray())
                : drift < StillDriftPx ? Similarity2D.Identity
                : null;
            if (aligned is not { } toReference) return none;

            var toFrame = toReference.Inverse();
            var inFrame = Array.ConvertAll(centers, toFrame.Apply);
            for (var i = 0; i < centers.Length; i++)
                if (!Inside(inFrame[i])) rejected[i] = true;

            foreach (var blob in blobs)
            {
                var p = toReference.Apply(blob.Center);
                var i = grid.Nearest(p, MatchPx);
                if (i >= 0 && !bits[i][bit] && blob.Flux / reference[i].Flux is >= MinFluxRatio and <= MaxFluxRatio)
                {
                    bits[i][bit] = true;
                    continue;
                }
                // No reference blob here, a second blob on the same one, or the wrong brightness.
                grid.Within(p, SuspectPx, near);
                foreach (var j in near) rejected[j] = true;
            }

            // Second opinion: the pixel under each LED must agree with the blob matching. It does not when
            // a neighbour's blob swallowed this LED or was mistaken for it.
            var (lit, dark) = (c.PatternFrames[bit], c.AllOff);
            for (var i = 0; i < centers.Length; i++)
            {
                if (rejected[i]) continue;
                int x = (int)MathF.Round(inFrame[i].X), y = (int)MathF.Round(inFrame[i].Y);
                if (lit[x, y] - dark[x, y] >= LitFraction * reference[i].Peak != bits[i][bit]) rejected[i] = true;
            }
        }

        var byId = new Dictionary<int, Observation>();
        var duplicates = new HashSet<int>();
        for (var i = 0; i < bits.Length; i++)
        {
            if (rejected[i] || codes.Decode(bits[i]) is not { } id) continue;
            var corrected = false;
            for (var bit = 0; bit < codes.Bits; bit++) corrected |= bits[i][bit] != codes.IsOn(id, bit);
            if (!byId.TryAdd(id, new Observation(centers[i], corrected ? 0.5f : 1f))) duplicates.Add(id);
        }
        foreach (var id in duplicates) byId.Remove(id);
        return new StopObservations(w, h, byId, drift);
    }
}
