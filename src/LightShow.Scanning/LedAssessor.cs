using System.Numerics;
using LightShow.Core;
using LightShow.Scanning.Reconstruction;

namespace LightShow.Scanning;

/// <summary>Turns a reconstruction into per-LED status, confidence and a position for every LED of the chain.</summary>
public static class LedAssessor
{
    public const int MinObservations = 2;
    public const double MaxResidualPx = 2, MinTriangulationAngleDeg = 5;
    /// <summary>An LED farther than this many median neighbor spacings from both chain neighbors is an outlier; the first
    /// and the last LED of a device when that far from both of the two LEDs next to it.</summary>
    public const double OutlierSpacingFactor = 3;

    /// <summary>
    /// One <see cref="Led"/> per entry of <paramref name="chainOrder"/>, in the same order. The scan id of an
    /// LED is its index in <paramref name="chainOrder"/>; ids in <paramref name="r"/> outside it are ignored.
    /// Chain neighbors are LEDs of the same <see cref="LedRef.DeviceId"/> ordered by <see cref="LedRef.LocalIndex"/>.
    /// <list type="bullet">
    /// <item><b>Measured</b>: observations ≥ 2, residual ≤ 2 px and triangulation angle ≥ 5°.</item>
    /// <item><b>Uncertain</b>: has an estimate that fails one of those limits, or is a chain outlier: farther
    /// than 3 × the device's median neighbor spacing (× the index gap, where LEDs in between have no estimate)
    /// from the nearest estimated LED on <i>both</i> sides. The first and the last estimated LED of a device have
    /// one side only: they are outliers when that far from both the next estimated LED and the one after it, so a
    /// wrong second LED does not flag a good first one. A device with fewer than 3 estimates is not tested.</item>
    /// <item><b>Interpolated</b>: no estimate. Linear by local index between the nearest Measured LEDs before
    /// and after it on the device; a copy of the nearest one when there is none on one side; the centroid of
    /// the device's Uncertain estimates when it has no Measured LED; the centroid of all Measured LEDs when
    /// the device has no estimate at all (the origin if nothing was measured anywhere).</item>
    /// </list>
    /// <b>Wall mode</b> (<see cref="ScanMode.Wall2D"/>, a <see cref="Reconstructor.Solve2D"/> result): there is
    /// one view and no depth to constrain, so Measured = observations ≥ 1 and residual ≤ 2 px; the angle rule
    /// is skipped. Everything else is the same.
    /// <para>
    /// <b>Confidence</b>: Measured min(1, 0.6 + 0.1 · min(observations, 4)), i.e. 0.7 / 0.8 / 0.9 / 1.0 for
    /// 1 (wall mode only) / 2 / 3 / ≥ 4 observations; Uncertain 0.4; Interpolated 0.3 between two Measured LEDs, 0.2 copied from one,
    /// 0.1 at a centroid, 0 when nothing was measured.
    /// </para>
    /// </summary>
    public static List<Led> Assess(IReadOnlyList<LedRef> chainOrder, ReconstructionResult r, ScanMode mode = ScanMode.Tree3D)
    {
        var wall = mode == ScanMode.Wall2D;
        ArgumentNullException.ThrowIfNull(chainOrder);
        ArgumentNullException.ThrowIfNull(r);

        var leds = chainOrder.Select((led, id) =>
            r.Points.TryGetValue(id, out var p) && float.IsFinite(p.Position.X + p.Position.Y + p.Position.Z)
                ? new Led
                {
                    Ref = led, Position = p.Position, Observations = p.Observations,
                    Status = p.Observations >= (wall ? 1 : MinObservations) && p.ResidualPx <= MaxResidualPx
                             && (wall || p.MaxTriangulationAngleDeg >= MinTriangulationAngleDeg)
                        ? LedStatus.Measured : LedStatus.Uncertain,
                }
                : new Led { Ref = led, Status = LedStatus.Interpolated }).ToList();

        var devices = leds.GroupBy(l => l.Ref.DeviceId).Select(g => g.OrderBy(l => l.Ref.LocalIndex).ToArray()).ToList();

        foreach (var device in devices)
        {
            var estimated = device.Where(l => l.Status != LedStatus.Interpolated).ToArray();
            int Gap(int a, int b) => Math.Abs(estimated[b].Ref.LocalIndex - estimated[a].Ref.LocalIndex);
            float Dist(int a, int b) => Vector3.Distance(estimated[a].Position, estimated[b].Position);

            var spacings = Enumerable.Range(0, Math.Max(0, estimated.Length - 1)).Where(k => Gap(k, k + 1) == 1).Select(k => Dist(k, k + 1)).Order().ToArray();
            if (spacings.Length == 0 || !(spacings[spacings.Length / 2] > 0)) continue;
            var limit = OutlierSpacingFactor * spacings[spacings.Length / 2];
            bool Far(int k, int from) => Dist(k, from) > limit * Gap(k, from);
            int last = estimated.Length - 1;
            if (last < 2) continue;
            for (var k = 0; k <= last; k++)
                if (k == 0 ? Far(0, 1) && Far(0, 2)
                    : k == last ? Far(last, last - 1) && Far(last, last - 2)
                    : Far(k, k - 1) && Far(k, k + 1))
                    estimated[k].Status = LedStatus.Uncertain;
        }

        static Vector3? Centroid(IEnumerable<Led> of) =>
            of.Select(l => l.Position).ToArray() is { Length: > 0 } p ? p.Aggregate(Vector3.Add) / p.Length : null;

        var allMeasured = Centroid(leds.Where(l => l.Status == LedStatus.Measured));
        foreach (var device in devices)
        {
            var measured = device.Where(l => l.Status == LedStatus.Measured).ToArray();
            var fallback = Centroid(device.Where(l => l.Status == LedStatus.Uncertain)) ?? allMeasured;
            foreach (var led in device.Where(l => l.Status == LedStatus.Interpolated))
            {
                var before = measured.LastOrDefault(m => m.Ref.LocalIndex < led.Ref.LocalIndex);
                var after = measured.FirstOrDefault(m => m.Ref.LocalIndex > led.Ref.LocalIndex);
                if (before is not null && after is not null)
                {
                    var t = (led.Ref.LocalIndex - before.Ref.LocalIndex) / (float)(after.Ref.LocalIndex - before.Ref.LocalIndex);
                    (led.Position, led.Confidence) = (Vector3.Lerp(before.Position, after.Position, t), 0.3f);
                }
                else if ((before ?? after) is { } nearest)
                    (led.Position, led.Confidence) = (nearest.Position, 0.2f);
                else if (fallback is { } centroid)
                    (led.Position, led.Confidence) = (centroid, 0.1f);
            }
        }

        foreach (var led in leds)
            if (led.Status == LedStatus.Measured) led.Confidence = Math.Min(1f, 0.6f + 0.1f * Math.Min(led.Observations, 4));
            else if (led.Status == LedStatus.Uncertain) led.Confidence = 0.4f;
        return leds;
    }
}
