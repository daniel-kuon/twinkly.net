using System.Numerics;
using LightShow.Core;
using LightShow.Scanning.Reconstruction;

namespace LightShow.Scanning;

/// <summary>A line of sight to an LED in installation coordinates. For a wall the origin is the LED's place on the
/// wall and the direction points out of it.</summary>
public readonly record struct LedRay(Vector3 Origin, Vector3 Direction);

/// <summary>Where the camera stands relative to an installation that is already scanned, worked out from LEDs with a
/// known position and the pixels they are seen at now. Turns a pixel into a place (wall) or a line of sight (tree),
/// and a place back into a pixel.</summary>
public sealed class CameraFix
{
    /// <summary>A known LED agrees with the fix when it is seen within this many pixels of where the fix puts it.</summary>
    public const float AgreePixels = 4;

    private readonly Similarity2D _toWall, _toPicture; // wall: (u, −v) ↔ (x, y)
    private readonly Scene? _scene;                     // tree: one posed camera
    private readonly double _cx, _cy;
    private readonly Similarity2D _moved = Similarity2D.Identity; // by hand, in the picture

    private CameraFix(Similarity2D toWall) => (_toWall, _toPicture) = (toWall, toWall.Inverse());
    private CameraFix(Scene scene, double cx, double cy) => (_scene, _cx, _cy) = (scene, cx, cy);

    public bool IsWall => _scene == null;
    /// <summary>Lined up by the user (<see cref="Moved"/>, <see cref="Guess"/>), not measured.</summary>
    public bool IsByHand { get; private init; }

    /// <summary>The same place with everything shown shifted, scaled and turned in the picture: the user lines the known
    /// LEDs up with the lights. For a tree that is an approximation, good for a camera that stands nearly where it stood.</summary>
    public CameraFix Moved(Similarity2D inPicture) => new(this, _moved.Then(inPicture)) { IsByHand = true };

    private CameraFix(CameraFix of, Similarity2D moved) =>
        (_toWall, _toPicture, _scene, _cx, _cy, _moved) = (of._toWall, of._toPicture, of._scene, of._cx, of._cy, moved);

    /// <summary>A wall seen straight on that fills most of the picture: something to line up by hand when nothing is
    /// known about the camera. Null without two LEDs in different places.</summary>
    public static CameraFix? Guess(IReadOnlyList<Led> leds, int width, int height)
    {
        if (leds.Count == 0 || width <= 0 || height <= 0) return null;
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var l in leds) (min, max) = (Vector2.Min(min, new(l.Position.X, l.Position.Y)), Vector2.Max(max, new(l.Position.X, l.Position.Y)));
        float metersPerPixel = Math.Max((max.X - min.X) / width, (max.Y - min.Y) / height) / 0.8f;
        if (!(metersPerPixel > 0) || !float.IsFinite(metersPerPixel)) return null;
        return new CameraFix(new Similarity2D(metersPerPixel, 0, (min + max) / 2 - metersPerPixel * new Vector2(width / 2f, -height / 2f))) { IsByHand = true };
    }
    /// <summary>The known LEDs that are seen where the fix says they should be.</summary>
    public IReadOnlyList<int> Agreeing { get; private init; } = [];

    /// <summary>Known LEDs needed: 3 for a wall, 8 for a tree.</summary>
    public static int MinLeds(ScanMode mode) => mode == ScanMode.Wall2D ? 3 : Pnp.MinPoints;

    /// <summary>The fix from LEDs seen now. Wall: a turn, scale and shift between picture and wall (least squares, LEDs
    /// that do not fit left out). Tree: the camera's pose (RANSAC PnP) with the scan's focal length and distortion.</summary>
    /// <param name="leds">In chain order; only <see cref="LedStatus.Measured"/> and <see cref="LedStatus.Manual"/> ones are used.</param>
    /// <param name="seen">LED index → pixel in a picture of <paramref name="width"/> x <paramref name="height"/>.</param>
    /// <param name="agreePixels">Wall: how far off a known LED may be seen and still agree. More than usual is for lights
    /// that hang differently by now: the fix is then the best one for all of them.</param>
    /// <returns>Null if it cannot be worked out; <paramref name="error"/> then says why.</returns>
    public static CameraFix? From(IReadOnlyList<Led> leds, ScanMode mode, ScanCalibration? calibration, IReadOnlyDictionary<int, Vector2> seen,
        int width, int height, out string error, float agreePixels = AgreePixels)
    {
        int[] ids = [.. seen.Keys.Where(i => i >= 0 && i < leds.Count && leds[i].Status is LedStatus.Measured or LedStatus.Manual).Order()];
        error = $"Only {ids.Length} LEDs with a known position were seen; {MinLeds(mode)} are needed. Point the camera so that more of the lights are in the picture.";
        if (ids.Length < MinLeds(mode)) return null;

        if (mode == ScanMode.Wall2D)
        {
            static Vector2 Flip(Vector2 p) => new(p.X, -p.Y);
            Similarity2D Fit(int[] of) => Similarity2D.Fit([.. of.Select(i => (Flip(seen[i]), new Vector2(leds[i].Position.X, leds[i].Position.Y)))]);
            float Off(Similarity2D t, int i) => Vector2.Distance(t.Apply(Flip(seen[i])), new Vector2(leds[i].Position.X, leds[i].Position.Y)) / t.Scale;
            var all = Fit(ids);
            // An LED seen at its reflection must not pull the fit: fit again on those that agree roughly, then keep those that agree.
            float[] off = [.. ids.Select(i => Off(all, i)).Order()];
            int[] rough = [.. ids.Where(i => Off(all, i) <= Math.Max(agreePixels, 3 * off[off.Length / 2]))];
            if (rough.Length < 3) return null;
            var fit = Fit(rough);
            int[] agreeing = [.. ids.Where(i => Off(fit, i) <= agreePixels)];
            if (!(fit.Scale > 0) || !float.IsFinite(fit.Scale) || agreeing.Length < 3 || 2 * agreeing.Length < ids.Length)
            {
                error = "The known LEDs are not seen where the scan has them. Check that the camera sees the lights as it did for the scan.";
                return null;
            }
            return new CameraFix(fit) { Agreeing = agreeing };
        }

        if (calibration is not { FocalPixels: > 0, ImageWidth: > 0 } cal)
        {
            error = "The installation has no camera facts yet: scan it in 3D first.";
            return null;
        }
        // Another resolution of the same camera scales the focal length; another picture shape is another camera.
        double scale = (double)width / cal.ImageWidth;
        if (Math.Abs(height - cal.ImageHeight * scale) > 2)
        {
            error = $"The picture is {width} x {height}, the scan was made at {cal.ImageWidth} x {cal.ImageHeight}. Use the same camera, held the same way, as for the scan.";
            return null;
        }
        double cx = width / 2.0, cy = height / 2.0;
        var scene = new Scene([ids.ToDictionary(i => i, i => (U: seen[i].X - cx, V: seen[i].Y - cy))], cal.FocalPixels * scale) { K1 = double.IsFinite(cal.K1) ? cal.K1 : 0 };
        foreach (int i in ids) scene.Points[i] = new V3(leds[i].Position.X, leds[i].Position.Y, leds[i].Position.Z);
        error = "Where the camera stands could not be worked out from the known LEDs it sees. Move so that more of them are in the picture.";
        try
        {
            if (!Pnp.TryAddStop(scene, 0)) return null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null; // numerical breakdown in the linear algebra: same as "no pose"
        }
        int[] fits = [.. ids.Where(i => scene.Residual(0, i) <= AgreePixels * scale)];
        return fits.Length < Pnp.MinPoints ? null : new CameraFix(scene, cx, cy) { Agreeing = fits };
    }

    /// <summary>Where a place shows in the picture; null behind the camera. Not clipped to the picture.</summary>
    public Vector2? PixelOf(Vector3 position)
    {
        if (_scene == null)
        {
            var p = _toPicture.Apply(new Vector2(position.X, position.Y));
            return _moved.Apply(new Vector2(p.X, -p.Y));
        }
        return _scene.Project(_scene.Cams[0]!, new V3(position.X, position.Y, position.Z), out double u, out double v)
            ? _moved.Apply(new Vector2((float)(u + _cx), (float)(v + _cy))) : null;
    }

    /// <summary>The line of sight through a pixel.</summary>
    public LedRay Ray(Vector2 pixel)
    {
        pixel = _moved.Inverse().Apply(pixel);
        if (_scene == null)
        {
            var p = _toWall.Apply(new Vector2(pixel.X, -pixel.Y));
            return new LedRay(new Vector3(p.X, p.Y, 0), Vector3.UnitZ);
        }
        var cam = _scene.Cams[0]!;
        return new LedRay(cam.C.ToVector3(), _scene.Ray(cam, pixel.X - _cx, pixel.Y - _cy).ToVector3());
    }
}

/// <summary>Puts an LED where the lines of sight to it say.</summary>
public static class LedPlacer
{
    /// <summary>Lines of sight to one LED agree when the place where they cross is within this many meters of each.</summary>
    // ponytail: a fixed 2.5 cm (a click a few pixels off at a few meters); make it grow with the camera's distance if
    // installations seen from far away get honest clicks refused.
    public const float AgreeMeters = 0.025f;

    private static V3 D(Vector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>Where the lines cross, if two of them are at least <see cref="LedAssessor.MinTriangulationAngleDeg"/> apart.</summary>
    private static Vector3? Crossing(IReadOnlyList<LedRay> rays) =>
        rays.Count >= 2 && Triangulation.TryTriangulate([.. rays.Select(r => (D(r.Origin), D(r.Direction).Normalized))], out var point, out double angle)
                        && angle >= LedAssessor.MinTriangulationAngleDeg ? point.ToVector3() : null;

    /// <summary>The lines are from different sides but do not meet in one place (farther than <see cref="AgreeMeters"/>
    /// from one of them): they are not all lines of sight to the same LED.</summary>
    public static bool Disagree(IReadOnlyList<LedRay> rays) => Crossing(rays) is { } point && rays.Any(r =>
    {
        var d = Vector3.Normalize(r.Direction);
        var to = point - r.Origin;
        return !((to - d * Vector3.Dot(to, d)).Length() <= AgreeMeters);
    });

    /// <summary>The place of LED <paramref name="index"/> from its lines of sight. Wall: where the newest one meets the
    /// wall. Tree: where they cross, if two of them are at least <see cref="LedAssessor.MinTriangulationAngleDeg"/>
    /// apart; else on the newest one, as far out as the nearest placed LEDs before and after it on its string
    /// (interpolated by index), which is a guess: <c>Certain</c> is false.</summary>
    /// <returns>Null without a line of sight, (tree) for lines that <see cref="Disagree"/>, or (tree, one line)
    /// without a placed LED on its string.</returns>
    public static (Vector3 Position, bool Certain)? Place(IReadOnlyList<Led> leds, int index, IReadOnlyList<LedRay> rays, bool wall)
    {
        if (rays.Count == 0) return null;
        var ray = rays[^1];
        if (wall) return (ray.Origin, true);

        if (Crossing(rays) is { } point) return Disagree(rays) ? null : (point, true);

        var led = leds[index];
        (float Depth, int At)? Nearest(int step)
        {
            for (int i = index + step; i >= 0 && i < leds.Count && leds[i].Ref.DeviceId == led.Ref.DeviceId; i += step)
                if (leds[i].Status is LedStatus.Measured or LedStatus.Manual) return (Vector3.Dot(leds[i].Position - ray.Origin, ray.Direction), leds[i].Ref.LocalIndex);
            return null;
        }
        var (a, b) = (Nearest(-1), Nearest(1));
        float? depth = a is { } before && b is { } after
            ? float.Lerp(before.Depth, after.Depth, (led.Ref.LocalIndex - before.At) / (float)(after.At - before.At))
            : (a ?? b)?.Depth;
        return depth is > 0 ? (ray.Origin + ray.Direction * depth.Value, false) : null;
    }
}
