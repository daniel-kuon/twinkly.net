using System.Numerics;
using LightShow.Core;
using LightShow.Scanning.Reconstruction;

namespace LightShow.Scanning;

/// <param name="Predicted">Pixel where the LED should appear given its stored position; NaN when that position is behind the camera.</param>
/// <param name="Observed">Pixel where the stop actually saw it. Always set for now: unseen LEDs are not reported (see <see cref="Verifier.Verify"/>).</param>
/// <param name="ErrorPx">Distance between the two; +∞ when the stored position is behind the camera.</param>
public sealed record VerificationIssue(LedRef Led, Vector2 Predicted, Vector2? Observed, double ErrorPx);

/// <summary>Checks stored LED positions against one extra stop from a fresh viewpoint.</summary>
public static class Verifier
{
    /// <summary>
    /// Poses the stop against the stored positions (RANSAC PnP, so misplaced LEDs do not drag the pose) and
    /// reports every observed LED whose stored position reprojects more than <paramref name="thresholdPx"/>
    /// from where it was seen, ordered by scan id.
    /// <para>
    /// <paramref name="leds"/> must be in chain order (scan id = index, as from <see cref="LedAssessor.Assess"/>),
    /// positions in the installation frame. <paramref name="focalPixels"/> is the focal length of the scan
    /// (<see cref="ReconstructionResult.FocalPixels"/>) and <paramref name="k1"/> its radial lens distortion
    /// (<see cref="ReconstructionResult.K1"/>; without it, LEDs near the image corners of a wide-angle phone are
    /// reported although they did not move), both valid for a stop of the same resolution; the principal
    /// point is the image center. Both are kept in <see cref="Installation.Calibration"/>. Interpolated LEDs are checked but do not take part in the pose. LEDs with
    /// <see cref="Led.Confidence"/> 0 that are not <see cref="LedStatus.Manual"/> have no position at all
    /// (origin placeholders) and are skipped entirely.
    /// </para>
    /// <para>
    /// Returns an empty list — it never throws for bad observations — when the stop cannot be posed: fewer
    /// than 8 observed LEDs with a known position, or no pose that most of them agree with. So "empty" means
    /// "nothing found", which includes "could not check"; a caller that needs the difference should require
    /// a minimum number of observations up front.
    /// </para>
    /// <para>
    /// Not available in wall mode: a <see cref="Reconstructor.Solve2D"/> result has no camera model
    /// (<see cref="ReconstructionResult.FocalPixels"/> is 0), and a focal length of 0 gives an empty list.
    /// </para>
    /// <para>LEDs the stop did not see are never reported: on a tree, not being seen is normal (occlusion).</para>
    /// </summary>
    public static IReadOnlyList<VerificationIssue> Verify(StopObservations stop, IReadOnlyList<Led> leds, double focalPixels, double thresholdPx = 6, double k1 = 0)
    {
        ArgumentNullException.ThrowIfNull(stop);
        ArgumentNullException.ThrowIfNull(leds);
        if (!(focalPixels > 0)) return [];

        double cx = stop.Width / 2.0, cy = stop.Height / 2.0;
        var obs = stop.ById
            .Where(kv => kv.Key >= 0 && kv.Key < leds.Count && float.IsFinite(kv.Value.Pixel.X + kv.Value.Pixel.Y)
                         && (leds[kv.Key].Confidence > 0 || leds[kv.Key].Status == LedStatus.Manual))
            .ToDictionary(kv => kv.Key, kv => (U: kv.Value.Pixel.X - cx, V: kv.Value.Pixel.Y - cy));
        static V3 World(Led l) => new(l.Position.X, l.Position.Y, l.Position.Z);

        var scene = new Scene([obs], focalPixels) { K1 = double.IsFinite(k1) ? k1 : 0 };
        foreach (var id in obs.Keys)
            if (leds[id].Status != LedStatus.Interpolated) scene.Points[id] = World(leds[id]);
        try
        {
            if (!Pnp.TryAddStop(scene, 0)) return [];
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return []; // numerical breakdown in the linear algebra: same as "no pose"
        }

        var issues = new List<VerificationIssue>();
        foreach (var id in obs.Keys.Order())
        {
            var seen = stop.ById[id].Pixel;
            if (!scene.Project(scene.Cams[0]!, World(leds[id]), out var u, out var v))
            {
                issues.Add(new VerificationIssue(leds[id].Ref, new Vector2(float.NaN), seen, double.PositiveInfinity));
                continue;
            }
            var predicted = new Vector2((float)(u + cx), (float)(v + cy));
            var error = Vector2.Distance(predicted, seen);
            if (error > thresholdPx) issues.Add(new VerificationIssue(leds[id].Ref, predicted, seen, error));
        }
        return issues;
    }
}
