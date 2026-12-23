using System.Buffers;
using System.Numerics;

namespace LightShow.Scanning;

/// <summary>
/// One bright spot. <see cref="Center"/> is the intensity-weighted centroid in pixels, <see cref="Area"/>
/// the pixel count, <see cref="Peak"/> the largest and <see cref="Flux"/> the sum of (lit − dark) over it.
/// </summary>
public sealed record Blob(Vector2 Center, float Area, float Peak)
{
    public float Flux { get; init; }
}

public sealed record BlobOptions(byte MinDelta = 40, int MinArea = 2, int MaxArea = 2000);

public static class BlobDetector
{
    // Two basins are one blob unless the dip between them goes below this fraction of the lower peak.
    // Sensor noise on a flat (saturated) top stays above it; two LEDs 3 px apart dip to about 0.88.
    private const double MergeSaddle = 0.95;

    /// <summary>
    /// Thresholds (lit − dark) at <see cref="BlobOptions.MinDelta"/> and returns one blob per intensity
    /// peak: every pixel above the threshold joins the peak it reaches by steepest ascent, and peaks without
    /// a real dip between them (noise on a saturated top) are merged. Touching LEDs with a dip between them
    /// stay separate blobs instead of one connected component.
    /// </summary>
    public static IReadOnlyList<Blob> Detect(GrayImage lit, GrayImage dark, BlobOptions? o = null)
    {
        o ??= new BlobOptions();
        if (lit.Width != dark.Width || lit.Height != dark.Height)
            throw new ArgumentException($"Image sizes differ: {lit.Width}x{lit.Height} vs {dark.Width}x{dark.Height}.", nameof(dark));
        int w = lit.Width, h = lit.Height;
        byte[] a = lit.Pixels, d = dark.Pixels;

        var hot = new List<int>();
        for (var i = 0; i < a.Length; i++)
            if (a[i] - d[i] >= o.MinDelta) hot.Add(i);

        // Two maps over the whole picture, -1 where a pixel is not hot. Arrays, not dictionaries, and every chain is
        // shortened as it is walked: a frame that is bright all over (a lamp switched on, the exposure jumped) costs
        // one pass, not one walk across the plateau per pixel. Its blobs are larger than MaxArea and dropped below.
        int[] peakOf = ArrayPool<int>.Shared.Rent(a.Length), joined = ArrayPool<int>.Shared.Rent(a.Length);
        try
        {
            peakOf.AsSpan(0, a.Length).Fill(-1);
            joined.AsSpan(0, a.Length).Fill(-1);

            // Uphill neighbour of each hot pixel (itself for a peak). Ties are ordered by index so that an
            // exactly flat top has one peak.
            foreach (var i in hot)
            {
                int x = i % w, y = i / w, best = i, bestDelta = a[i] - d[i];
                for (var ny = Math.Max(0, y - 1); ny <= Math.Min(h - 1, y + 1); ny++)
                    for (var nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1); nx++)
                    {
                        var n = ny * w + nx;
                        var delta = a[n] - d[n];
                        if (delta > bestDelta || (delta == bestDelta && n > best)) (best, bestDelta) = (n, delta);
                    }
                peakOf[i] = best;
            }
            // From here on: pixel -> its peak pixel. Everything on the way up gets the peak written back.
            foreach (var i in hot)
            {
                var peak = i;
                while (peakOf[peak] != peak) peak = peakOf[peak];
                for (var p = i; p != peak;)
                {
                    var next = peakOf[p];
                    peakOf[p] = peak;
                    p = next;
                }
            }

            // Union-find over peaks: join basins that touch at a pixel pair nearly as bright as the lower peak.
            // joined[peak] is the peak it was joined to; negative for the one that stands for its blob.
            int Find(int peak)
            {
                while (joined[peak] >= 0)
                {
                    var next = joined[peak];
                    if (joined[next] >= 0) joined[peak] = joined[next];
                    peak = next;
                }
                return peak;
            }
            foreach (var i in hot)
            {
                int x = i % w, peak = peakOf[i];
                // Right, down-left, down, down-right: every adjacent pair once.
                foreach (var n in (ReadOnlySpan<int>)[x + 1 < w ? i + 1 : -1, x > 0 ? i + w - 1 : -1, i + w, x + 1 < w ? i + w + 1 : -1])
                {
                    if (n < 0 || n >= a.Length) continue;
                    var other = peakOf[n];
                    if (other < 0 || other == peak) continue;
                    var saddle = Math.Min(a[i] - d[i], a[n] - d[n]);
                    if (saddle < MergeSaddle * Math.Min(a[peak] - d[peak], a[other] - d[other])) continue;
                    int p = Find(peak), q = Find(other);
                    if (p != q) joined[p] = q;
                }
            }

            // Blobs in the order their first pixel comes; joined[peak] = -2 - (number of the blob) once it has one.
            var sums = new List<(double W, double X, double Y, int Area, int Peak)>();
            foreach (var i in hot)
            {
                var delta = a[i] - d[i];
                var key = Find(peakOf[i]);
                if (joined[key] == -1)
                {
                    joined[key] = -2 - sums.Count;
                    sums.Add(default);
                }
                var s = sums[-2 - joined[key]];
                sums[-2 - joined[key]] = (s.W + delta, s.X + delta * (double)(i % w), s.Y + delta * (double)(i / w), s.Area + 1, Math.Max(s.Peak, delta));
            }

            var blobs = new List<Blob>(sums.Count);
            foreach (var s in sums)
                if (s.Area >= o.MinArea && s.Area <= o.MaxArea)
                    blobs.Add(new Blob(new Vector2((float)(s.X / s.W), (float)(s.Y / s.W)), s.Area, s.Peak) { Flux = (float)s.W });
            return blobs;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(peakOf);
            ArrayPool<int>.Shared.Return(joined);
        }
    }
}
