using System.Numerics;
using LightShow.App.Controls;

namespace LightShow.App.Tests;

public sealed class ViewCameraTests
{
    private const float W = 800, H = 600;
    private static readonly ViewCamera Cam = new(new Vector3(0, 1, 0), 0.6f, 0.25f, 4f);
    private static readonly Vector3[] Points =
    [
        new(0, 0, 0), new(0.3f, 0.5f, 0.1f), new(-0.4f, 1.0f, 0.2f), new(0.2f, 1.6f, -0.3f), new(0, 2, 0),
    ];

    private static void Near(Vector2 expected, Vector2 actual, float tolerance = 0.01f) =>
        Assert.True(Vector2.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    [Fact]
    public void Target_projects_to_viewport_center()
    {
        Assert.True(Cam.Projection(W, H).Project(Cam.Target, out var screen, out float depth));
        Near(new Vector2(W / 2, H / 2), screen);
        Assert.Equal(Cam.Distance, depth, 4);
    }

    [Fact]
    public void Up_is_up_and_right_is_right()
    {
        var p = new ViewCamera(Vector3.Zero, 0f, 0f, 4f).Projection(W, H); // eye on +Z looking at the origin
        p.Project(new Vector3(0, 1, 0), out var up, out _);
        p.Project(new Vector3(1, 0, 0), out var right, out _);
        Assert.True(up.Y < H / 2 && MathF.Abs(up.X - W / 2) < 0.01f);
        Assert.True(right.X > W / 2 && MathF.Abs(right.Y - H / 2) < 0.01f);
    }

    [Fact]
    public void Tap_on_projected_point_selects_it()
    {
        var p = Cam.Projection(W, H);
        for (int i = 0; i < Points.Length; i++)
        {
            Assert.True(p.Project(Points[i], out var screen, out _));
            Assert.Equal(i, p.HitTest(Points, screen + new Vector2(2, -1), 10));
        }
    }

    [Fact]
    public void Tap_away_from_every_point_selects_nothing()
    {
        var p = Cam.Projection(W, H);
        p.Project(Points[4], out var screen, out _);
        Assert.Equal(-1, p.HitTest(Points, screen + new Vector2(0, -40), 10));
        Assert.Equal(-1, p.HitTest([], screen, 10));
    }

    [Fact]
    public void Of_two_points_under_the_tap_the_nearer_one_wins()
    {
        var p = Cam.Projection(W, H);
        var (origin, dir) = p.ScreenToRay(new Vector2(300, 200));
        Vector3[] stacked = [origin + dir * 5f, origin + dir * 3f];
        Assert.Equal(1, p.HitTest(stacked, new Vector2(300, 200), 10));
    }

    [Fact]
    public void Points_behind_the_camera_are_not_projected_or_hit()
    {
        var p = Cam.Projection(W, H);
        var behind = Cam.Position + (Cam.Position - Cam.Target);
        Assert.False(p.Project(behind, out _, out _));
        Assert.Equal(-1, p.HitTest([behind], new Vector2(W / 2, H / 2), 50));
    }

    [Fact]
    public void Screen_ray_passes_through_the_projected_point()
    {
        var p = Cam.Projection(W, H);
        foreach (var point in Points)
        {
            p.Project(point, out var screen, out _);
            var (origin, dir) = p.ScreenToRay(screen);
            Assert.Equal(Cam.Position, origin);
            float along = Vector3.Dot(point - origin, dir);
            Assert.True(Vector3.Distance(origin + dir * along, point) < 1e-3f);
        }
    }

    [Fact]
    public void Orbit_keeps_target_and_distance()
    {
        var c = Cam.Orbit(1.3f, -0.4f);
        Assert.Equal(Cam.Target, c.Target);
        Assert.Equal(Cam.Distance, c.Distance);
        Assert.Equal(Cam.Distance, Vector3.Distance(c.Position, c.Target), 4);
        Assert.NotEqual(Cam.Position, c.Position);
        c.Projection(W, H).Project(Cam.Target, out var screen, out _);
        Near(new Vector2(W / 2, H / 2), screen);
    }

    [Fact]
    public void Orbit_cannot_flip_over_the_pole()
    {
        var c = Cam.Orbit(0, 10f);
        Assert.True(c.Pitch < MathF.PI / 2);
        c.Projection(W, H).Project(c.Target + Vector3.UnitY, out var up, out _);
        Assert.True(up.Y < H / 2);
        Assert.True(Cam.Orbit(0, -10f).Pitch > -MathF.PI / 2);
    }

    [Fact]
    public void Pan_moves_the_scene_with_the_pointer()
    {
        var c = Cam.Pan(30, -20, H);
        Assert.Equal(Cam.Distance, c.Distance);
        c.Projection(W, H).Project(Cam.Target, out var screen, out _);
        Near(new Vector2(W / 2 + 30, H / 2 - 20), screen, 0.05f);
    }

    [Fact]
    public void Zoom_scales_distance_within_limits()
    {
        Assert.Equal(2f, Cam.Zoom(0.5f).Distance, 4);
        Assert.Equal(Cam.Target, Cam.Zoom(0.5f).Target);
        Assert.Equal(ViewCamera.MinDistance, Cam.Zoom(1e-9f).Distance);
        Assert.Equal(ViewCamera.MaxDistance, Cam.Zoom(1e9f).Distance);
    }

    [Fact]
    public void Fit_brings_every_point_into_view()
    {
        var far = new ViewCamera(new Vector3(50, 50, 50), 2f, -0.3f, 0.1f).Fit(Points);
        var p = far.Projection(W, H);
        foreach (var point in Points)
        {
            Assert.True(p.Project(point, out var s, out _));
            Assert.InRange(s.X, 0, W);
            Assert.InRange(s.Y, 0, H);
        }
        Assert.Equal(2f, far.Yaw);
        Assert.Equal(Cam, Cam.Fit([]));
        Assert.True(float.IsFinite(Cam.Fit([Vector3.One]).Distance) && Cam.Fit([Vector3.One]).Distance > 0);
    }

    [Fact]
    public void FitFlat_looks_straight_at_the_wall_and_shows_all_of_it()
    {
        Vector3 min = new(-1, 0, 0.2f), max = new(3, 1, 0.2f);
        foreach (var (w, h) in new[] { (800f, 600f), (200f, 600f) })
        {
            var camera = ViewCamera.FitFlat(min, max, w, h);
            Assert.Equal((0f, 0f), (camera.Yaw, camera.Pitch));
            var p = camera.Projection(w, h);
            Assert.True(p.Project(min, out var a, out _));
            Assert.True(p.Project(max, out var b, out _));
            Assert.True(a.X >= 0 && b.X <= w && b.Y >= 0 && a.Y <= h, $"{a}..{b} in {w} x {h}");
            Assert.True(a.X < b.X && a.Y > b.Y); // +X is right, +Y is up
            Assert.True((b.X - a.X) / w > 0.75f || (a.Y - b.Y) / h > 0.75f);
        }
    }
}
