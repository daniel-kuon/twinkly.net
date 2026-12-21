using System.Numerics;

namespace LightShow.App.Controls;

/// <summary>Orbit camera for the 3D point view: looks at <paramref name="Target"/> from <paramref name="Distance"/> meters away.
/// World is right-handed, +Y up. Yaw 0 / pitch 0 puts the eye on +Z; positive pitch raises it. Angles in radians.
/// Pure math, no Avalonia types.</summary>
public readonly record struct ViewCamera(Vector3 Target, float Yaw, float Pitch, float Distance)
{
    /// <summary>Vertical field of view, radians.</summary>
    public const float FieldOfView = MathF.PI / 4f;
    public const float MinDistance = 0.05f, MaxDistance = 200f;
    private const float MaxPitch = 1.5f; // just short of the pole, so "up" never degenerates

    /// <summary>A tree-sized default: looking at 1 m height from 4 m away.</summary>
    public static ViewCamera Default => new(new Vector3(0f, 1f, 0f), 0.6f, 0.25f, 4f);

    private Vector3 EyeDirection => new(MathF.Cos(Pitch) * MathF.Sin(Yaw), MathF.Sin(Pitch), MathF.Cos(Pitch) * MathF.Cos(Yaw));

    public Vector3 Position => Target + EyeDirection * Distance;

    public ViewCamera Orbit(float deltaYaw, float deltaPitch) =>
        this with { Yaw = Yaw + deltaYaw, Pitch = Math.Clamp(Pitch + deltaPitch, -MaxPitch, MaxPitch) };

    /// <summary>Multiplies the distance (below 1 zooms in).</summary>
    public ViewCamera Zoom(float factor) => this with { Distance = Math.Clamp(Distance * factor, MinDistance, MaxDistance) };

    /// <summary>Moves the target so that what was under the pointer follows a drag of (dx, dy) pixels
    /// (exact for points at the target's depth).</summary>
    public ViewCamera Pan(float dx, float dy, float viewportHeight)
    {
        var p = Projection(1f, viewportHeight);
        return this with { Target = Target + (p.Up * dy - p.Right * dx) * (Distance / p.FocalLength) };
    }

    /// <summary>Same viewing angle, re-aimed at the points' bounding box and far enough to see all of it. No points: unchanged.</summary>
    public ViewCamera Fit(IReadOnlyList<Vector3> points)
    {
        if (points.Count == 0) return this;
        Vector3 min = points[0], max = points[0];
        for (int i = 1; i < points.Count; i++) { min = Vector3.Min(min, points[i]); max = Vector3.Max(max, points[i]); }
        return Fit(min, max);
    }

    public ViewCamera Fit(Vector3 min, Vector3 max)
    {
        float radius = MathF.Max((max - min).Length() / 2f, 0.05f);
        // 1.4: margin, and room for a portrait viewport whose horizontal field of view is narrower.
        return this with { Target = (min + max) / 2f, Distance = Math.Clamp(radius / MathF.Sin(FieldOfView / 2f) * 1.4f, MinDistance, MaxDistance) };
    }

    /// <summary>Looking straight at the XY plane from +Z (a wall, +Y up), as close as still shows the whole box in a
    /// viewport of that pixel size, with a small margin.</summary>
    public static ViewCamera FitFlat(Vector3 min, Vector3 max, float width, float height)
    {
        float halfWidth = MathF.Max((max.X - min.X) / 2f, 0.05f), halfHeight = MathF.Max((max.Y - min.Y) / 2f, 0.05f);
        float aspect = width > 0f && height > 0f ? width / height : 1f;
        // 1.15: the margin. Half the depth is added so the nearest points fit too.
        float distance = MathF.Max(halfHeight, halfWidth / aspect) / MathF.Tan(FieldOfView / 2f) * 1.15f + (max.Z - min.Z) / 2f;
        return new ViewCamera((min + max) / 2f, 0f, 0f, Math.Clamp(distance, MinDistance, MaxDistance));
    }

    /// <summary>The camera's basis for a viewport of the given pixel size; build once per frame, then project every point with it.</summary>
    public ViewProjection Projection(float width, float height)
    {
        var forward = -EyeDirection;
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        return new ViewProjection(Position, right, Vector3.Cross(right, forward), forward,
            height / 2f / MathF.Tan(FieldOfView / 2f), new Vector2(width / 2f, height / 2f));
    }
}

/// <summary>A <see cref="ViewCamera"/> resolved for one viewport size: world ↔ screen pixels (origin top left, y down).</summary>
public readonly struct ViewProjection
{
    private const float NearPlane = 0.01f;

    public Vector3 Eye { get; }
    public Vector3 Right { get; }
    public Vector3 Up { get; }
    public Vector3 Forward { get; }
    /// <summary>Pixels per meter at one meter depth.</summary>
    public float FocalLength { get; }
    public Vector2 Center { get; }

    internal ViewProjection(Vector3 eye, Vector3 right, Vector3 up, Vector3 forward, float focalLength, Vector2 center) =>
        (Eye, Right, Up, Forward, FocalLength, Center) = (eye, right, up, forward, focalLength, center);

    /// <summary>False (and nothing useful in the outputs) for a point behind the camera.</summary>
    public bool Project(Vector3 world, out Vector2 screen, out float depth)
    {
        var d = world - Eye;
        depth = Vector3.Dot(d, Forward);
        if (depth < NearPlane) { screen = default; return false; }
        float k = FocalLength / depth;
        screen = new Vector2(Center.X + Vector3.Dot(d, Right) * k, Center.Y - Vector3.Dot(d, Up) * k);
        return true;
    }

    /// <summary>The world ray under a screen pixel; direction is normalized.</summary>
    public (Vector3 Origin, Vector3 Direction) ScreenToRay(Vector2 screen) =>
        (Eye, Vector3.Normalize(Forward * FocalLength + Right * (screen.X - Center.X) - Up * (screen.Y - Center.Y)));

    /// <summary>Index of the point whose projection is closest to <paramref name="screen"/> within
    /// <paramref name="maxPixels"/>, or -1. Of points about equally close on screen (within a pixel), the one nearer the camera wins.</summary>
    public int HitTest(IReadOnlyList<Vector3> points, Vector2 screen, float maxPixels)
    {
        int best = -1;
        float bestDistance = maxPixels, bestDepth = float.MaxValue;
        for (int i = 0; i < points.Count; i++)
        {
            if (!Project(points[i], out var s, out float depth)) continue;
            float distance = Vector2.Distance(s, screen);
            if (distance > maxPixels) continue;
            if (distance < bestDistance - 1f || (distance <= bestDistance + 1f && depth < bestDepth))
                (best, bestDistance, bestDepth) = (i, distance, depth);
        }
        return best;
    }
}
