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

        // Uphill neighbour of each hot pixel (itself for a peak). Ties are ordered by index so that an
        // exactly flat top has one peak.
        var uphill = new Dictionary<int, int>(hot.Count);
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
            uphill[i] = best;
        }
        var basin = new Dictionary<int, int>(hot.Count); // pixel -> its peak pixel
        foreach (var i in hot)
        {
            var peak = i;
            while (uphill[peak] != peak) peak = uphill[peak];
            basin[i] = peak;
        }

        // Union-find over peaks: join basins that touch at a pixel pair nearly as bright as the lower peak.
        var joined = new Dictionary<int, int>();
        int Find(int peak)
        {
            while (joined.TryGetValue(peak, out var next)) peak = next;
            return peak;
        }
        foreach (var i in hot)
        {
            int x = i % w, peak = basin[i];
            // Right, down-left, down, down-right: every adjacent pair once. Rows past the end are not hot.
            foreach (var n in (ReadOnlySpan<int>)[x + 1 < w ? i + 1 : -1, x > 0 ? i + w - 1 : -1, i + w, x + 1 < w ? i + w + 1 : -1])
            {
                if (!basin.TryGetValue(n, out var other) || other == peak) continue;
                var saddle = Math.Min(a[i] - d[i], a[n] - d[n]);
                if (saddle < MergeSaddle * Math.Min(a[peak] - d[peak], a[other] - d[other])) continue;
                int p = Find(peak), q = Find(other);
                if (p != q) joined[p] = q;
            }
        }

        var sums = new Dictionary<int, (double W, double X, double Y, int Area, int Peak)>();
        foreach (var i in hot)
        {
            var delta = a[i] - d[i];
            var key = Find(basin[i]);
            var s = sums.GetValueOrDefault(key);
            sums[key] = (s.W + delta, s.X + delta * (double)(i % w), s.Y + delta * (double)(i / w), s.Area + 1, Math.Max(s.Peak, delta));
        }

        var blobs = new List<Blob>(sums.Count);
        foreach (var s in sums.Values)
            if (s.Area >= o.MinArea && s.Area <= o.MaxArea)
                blobs.Add(new Blob(new Vector2((float)(s.X / s.W), (float)(s.Y / s.W)), s.Area, s.Peak) { Flux = (float)s.W });
        return blobs;
    }
}
