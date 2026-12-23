using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using LightShow.App.Controls;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class PointCloudViewTests(ITestOutputHelper output)
{
    private sealed class TimedView : PointCloudView
    {
        public readonly List<double> RenderMs = new(64);
        public long RenderBytes;
        public override void Render(DrawingContext context)
        {
            long start = Stopwatch.GetTimestamp(), bytes = GC.GetAllocatedBytesForCurrentThread();
            base.Render(context);
            RenderBytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
            RenderMs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    /// <summary>A cone-shaped spiral, like a string wound round a 2 m tree.</summary>
    private static Vector3[] Tree(int count) => Enumerable.Range(0, count).Select(i =>
    {
        float t = i / (float)count, radius = 0.8f * (1f - t), angle = t * 60f;
        return new Vector3(radius * MathF.Cos(angle), 2f * t, radius * MathF.Sin(angle));
    }).ToArray();

    private static (Window, T) Show<T>(T view) where T : PointCloudView
    {
        var window = new Window { Width = 800, Height = 600, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, view);
    }

    private static void RenderFrame()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static Point ScreenOf(PointCloudView view, Window window, int index)
    {
        Assert.True(view.Camera.Projection((float)view.Bounds.Width, (float)view.Bounds.Height).Project(view.Positions![index], out var s, out _));
        return view.TranslatePoint(new Point(s.X, s.Y), window)!.Value;
    }

    [AvaloniaFact]
    public void Renders_2000_points_within_50_ms()
    {
        var colors = new Rgb[2000];
        var (_, view) = Show(new TimedView
        {
            Positions = Tree(2000), Colors = colors, SelectedIndex = 7, DisplayUnit = CoordinateUnit.Percent,
            SlicePlane = new SlicePlane(SliceAxis.Y, 1f, 1.5f),
            Frustums = [new CameraFrustum(new Vector3(0, 1, 3), -Vector3.UnitZ, Vector3.UnitY, 1f, 0.75f)],
        });
        for (int frame = 0; frame < 30; frame++)
        {
            // What the effect preview does: new colors every frame.
            for (int i = 0; i < colors.Length; i++) colors[i] = Rgb.FromHsv((i + frame * 7) / 2000f, 1f, i % 10 == 0 ? 0f : 1f);
            view.InvalidateVisual();
            RenderFrame();
        }
        Assert.True(view.RenderMs.Count >= 20, $"only {view.RenderMs.Count} renders happened");
        var warm = view.RenderMs.Skip(5).Order().ToList(); // the first frames fill the brush cache and JIT
        output.WriteLine($"2000 points, {view.RenderMs.Count} renders: first {view.RenderMs[0]:0.00} ms, " +
                         $"median {warm[warm.Count / 2]:0.00} ms, max after warm-up {warm[^1]:0.00} ms");
        // The very first render is dominated by JIT and filling the brush cache; it is reported, not asserted.
        Assert.True(warm[^1] < 50, $"slowest warm render took {warm[^1]:0.0} ms");
    }

    [AvaloniaFact]
    public void Warm_render_does_not_allocate_per_point()
    {
        var colors = Enumerable.Range(0, 2000).Select(i => Rgb.FromHsv(i / 2000f, 1f, 1f)).ToArray();
        var (_, view) = Show(new TimedView { Positions = Tree(2000), Colors = colors });
        for (int i = 0; i < 5; i++) { view.InvalidateVisual(); RenderFrame(); }
        int rendersBefore = view.RenderMs.Count;
        view.RenderBytes = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++) { view.InvalidateVisual(); RenderFrame(); }
        long total = (GC.GetAllocatedBytesForCurrentThread() - before) / 10, inRender = view.RenderBytes / 10;
        output.WriteLine($"per frame: {inRender} bytes allocated inside Render, {total} including the headless compositor");
        Assert.Equal(rendersBefore + 10, view.RenderMs.Count);
        // Avalonia's draw-call recording costs about 40 kB for the 4000 ellipses; a brush per point would add 100 kB or more.
        Assert.True(inRender < 80_000, $"{inRender} bytes per frame");
    }

    [AvaloniaFact]
    public void First_positions_frame_the_camera_later_ones_keep_it()
    {
        var (_, view) = Show(new PointCloudView());
        view.Positions = [new(10, 10, 10), new(12, 11, 10)];
        Assert.Equal(new Vector3(11, 10.5f, 10), view.Camera.Target);
        var camera = view.Camera;
        view.Positions = [new(10, 10, 10), new(12, 11, 10), new(0, 0, 0)];
        Assert.Equal(camera, view.Camera);
        view.FitToPoints();
        Assert.Equal(new Vector3(6, 5.5f, 5), view.Camera.Target);
    }

    [AvaloniaFact]
    public void Tap_selects_the_point_under_the_pointer()
    {
        var (window, view) = Show(new PointCloudView { Positions = Tree(200) });
        var tapped = new List<int>();
        view.PointTapped += (_, i) => tapped.Add(i);

        var at = ScreenOf(view, window, 150) + new Avalonia.Vector(2, 1);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Assert.Equal(150, view.SelectedIndex);

        window.MouseDown(new Point(3, 3), MouseButton.Left);
        window.MouseUp(new Point(3, 3), MouseButton.Left);
        Assert.Equal(-1, view.SelectedIndex);
        Assert.Equal([150, -1], tapped);
    }

    [AvaloniaFact]
    public void Drag_orbits_around_the_target_without_selecting()
    {
        var (window, view) = Show(new PointCloudView { Positions = Tree(200), SelectedIndex = 5 });
        var before = view.Camera;
        var start = ScreenOf(view, window, 150);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Avalonia.Vector(60, 0));
        window.MouseMove(start + new Avalonia.Vector(120, 30));
        window.MouseUp(start + new Avalonia.Vector(120, 30), MouseButton.Left);

        Assert.Equal(before.Target, view.Camera.Target);
        Assert.Equal(before.Distance, view.Camera.Distance);
        Assert.True(view.Camera.Yaw < before.Yaw && view.Camera.Pitch > before.Pitch);
        Assert.Equal(5, view.SelectedIndex);
    }

    [AvaloniaFact]
    public void Right_drag_pans_and_wheel_zooms()
    {
        var (window, view) = Show(new PointCloudView { Positions = Tree(200) });
        var before = view.Camera;
        window.MouseDown(new Point(400, 300), MouseButton.Right);
        window.MouseMove(new Point(450, 320));
        window.MouseUp(new Point(450, 320), MouseButton.Right);
        Assert.NotEqual(before.Target, view.Camera.Target);
        Assert.Equal((before.Yaw, before.Pitch, before.Distance), (view.Camera.Yaw, view.Camera.Pitch, view.Camera.Distance));

        window.MouseWheel(new Point(400, 300), new Avalonia.Vector(0, 1));
        Assert.True(view.Camera.Distance < before.Distance);
        Assert.Equal(-1, view.SelectedIndex);
    }

    // ---- A wall, shown flat ----

    /// <summary>A wall 2 m wide and 1 m high, at z = 0.</summary>
    private static Vector3[] Wall() =>
        [.. from x in Enumerable.Range(0, 21) from y in Enumerable.Range(0, 11) select new Vector3(x * 0.1f, y * 0.1f, 0f)];

    private static Point ScreenOf(PointCloudView view, Window window, Vector3 world)
    {
        Assert.True(view.Camera.Projection((float)view.Bounds.Width, (float)view.Bounds.Height).Project(world, out var s, out _));
        return view.TranslatePoint(new Point(s.X, s.Y), window)!.Value;
    }

    /// <summary>Every point is inside the view, and the view is not zoomed out further than a small margin needs.</summary>
    private static void AssertFramed(PointCloudView view)
    {
        float w = (float)view.Bounds.Width, h = (float)view.Bounds.Height;
        var projection = view.Camera.Projection(w, h);
        Vector2 min = new(float.MaxValue), max = new(float.MinValue);
        foreach (var p in view.Positions!)
        {
            Assert.True(projection.Project(p, out var s, out _));
            (min, max) = (Vector2.Min(min, s), Vector2.Max(max, s));
        }
        Assert.True(min.X >= 0 && min.Y >= 0 && max.X <= w && max.Y <= h, $"{min}..{max} is not inside {w} x {h}");
        Assert.True((max.X - min.X) / w > 0.75f || (max.Y - min.Y) / h > 0.75f, $"{min}..{max} is small in {w} x {h}");
    }

    private static List<HandleDrag> Drags(PointCloudView view)
    {
        var drags = new List<HandleDrag>();
        view.HandleDragCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<HandleDrag>(drags.Add);
        return drags;
    }

    [AvaloniaFact]
    public void Flat_view_looks_straight_at_the_wall_frames_it_and_does_not_orbit()
    {
        var (window, view) = Show(new PointCloudView { Flat = true, Positions = Wall() });
        Assert.Equal((0f, 0f), (view.Camera.Yaw, view.Camera.Pitch));
        AssertFramed(view);

        var before = view.Camera;
        window.MouseDown(new Point(400, 300), MouseButton.Left);
        window.MouseMove(new Point(460, 300));
        window.MouseMove(new Point(520, 330));
        window.MouseUp(new Point(520, 330), MouseButton.Left);
        Assert.Equal(before, view.Camera);

        // Zoom and pan stay.
        window.MouseWheel(new Point(400, 300), new Avalonia.Vector(0, 1));
        Assert.True(view.Camera.Distance < before.Distance);
        window.MouseDown(new Point(400, 300), MouseButton.Right);
        window.MouseMove(new Point(450, 320));
        window.MouseUp(new Point(450, 320), MouseButton.Right);
        Assert.NotEqual(before.Target, view.Camera.Target);
        Assert.Equal((0f, 0f), (view.Camera.Yaw, view.Camera.Pitch));

        // Another wall is framed again, and so is the same one in a view of another shape.
        view.Positions = [.. Wall().Select(p => p * 3f)];
        AssertFramed(view);
        (view.Width, view.Height) = (250, 500);
        window.UpdateLayout();
        Assert.Equal(250, view.Bounds.Width);
        AssertFramed(view);
    }

    [AvaloniaFact]
    public void Leaving_flat_gives_the_orbit_back()
    {
        var (window, view) = Show(new PointCloudView { Flat = true, Positions = Tree(200) });
        view.Flat = false;
        Assert.NotEqual(0f, view.Camera.Yaw);
        var before = view.Camera;
        window.MouseDown(new Point(400, 300), MouseButton.Left);
        window.MouseMove(new Point(460, 300));
        window.MouseUp(new Point(460, 300), MouseButton.Left);
        Assert.NotEqual(before.Yaw, view.Camera.Yaw);
    }

    [AvaloniaFact]
    public void Dragging_a_handle_on_the_flat_view_moves_it_on_the_wall()
    {
        var (window, view) = Show(new PointCloudView
        {
            Flat = true, Positions = Wall(), Handles = [new ViewHandle(new Vector3(0.5f, 0.5f, 0f), "Center", Rgb.White)],
        });
        var drags = Drags(view);
        var camera = view.Camera;
        var start = ScreenOf(view, window, new Vector3(0.5f, 0.5f, 0f)) + new Avalonia.Vector(3, 2); // not exactly on its middle
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Avalonia.Vector(100, 0));
        window.MouseMove(start + new Avalonia.Vector(200, -100));
        window.MouseUp(start + new Avalonia.Vector(200, -100), MouseButton.Left);

        Assert.Equal(camera, view.Camera);
        Assert.Equal(3, drags.Count); // two moves and the end
        Assert.Equal((true, false), (drags[0].Start, drags[0].End));
        Assert.Equal((false, false), (drags[1].Start, drags[1].End));
        Assert.Equal((false, true), (drags[2].Start, drags[2].End));
        Assert.All(drags, d => Assert.Equal((0, 0f), (d.Index, d.Position.Z)));
        float metersPerPixel = camera.Distance / camera.Projection(800, 600).FocalLength;
        Assert.Equal(0.5f + 100 * metersPerPixel, drags[0].Position.X, 3);
        Assert.Equal(0.5f, drags[0].Position.Y, 3);
        Assert.Equal(0.5f + 200 * metersPerPixel, drags[2].Position.X, 3);
        Assert.Equal(0.5f + 100 * metersPerPixel, drags[2].Position.Y, 3); // up on the screen is up on the wall

        // A click beside the only handle puts it there.
        drags.Clear();
        var at = ScreenOf(view, window, new Vector3(1.5f, 0.2f, 0f));
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        var click = Assert.Single(drags);
        Assert.Equal((0, true, true), (click.Index, click.Start, click.End));
        Assert.Equal(1.5f, click.Position.X, 2);
        Assert.Equal(0.2f, click.Position.Y, 2);
        Assert.Equal(0f, click.Position.Z);

        // With two handles a click cannot know which one is meant.
        view.Handles = [.. view.Handles!, new ViewHandle(new Vector3(1f, 0.8f, 0f), "Ball 2", new Rgb(1, 0, 0))];
        drags.Clear();
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Assert.Empty(drags);
        // The second one is dragged by its own index.
        var second = ScreenOf(view, window, new Vector3(1f, 0.8f, 0f));
        window.MouseDown(second, MouseButton.Left);
        window.MouseMove(second + new Avalonia.Vector(30, 0));
        window.MouseUp(second + new Avalonia.Vector(30, 0), MouseButton.Left);
        Assert.All(drags, d => Assert.Equal(1, d.Index));
        Assert.Equal(2, drags.Count);
    }

    [AvaloniaFact]
    public void Dragging_a_handle_in_3D_moves_it_in_the_screen_plane_and_does_not_orbit()
    {
        var handle = new Vector3(0.2f, 1.5f, 0.1f);
        var (window, view) = Show(new PointCloudView { Positions = Tree(200), Handles = [new ViewHandle(handle, "Ball 1", new Rgb(1, 0, 0))] });
        var drags = Drags(view);
        var camera = view.Camera;
        var start = ScreenOf(view, window, handle);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Avalonia.Vector(80, 40));
        window.MouseUp(start + new Avalonia.Vector(80, 40), MouseButton.Left);

        Assert.Equal(camera, view.Camera);
        Assert.Equal(-1, view.SelectedIndex);
        Assert.Equal(2, drags.Count);
        var projection = camera.Projection(800, 600);
        Assert.True(projection.Project(handle, out _, out float depth));
        Assert.True(projection.Project(drags[^1].Position, out var screen, out float newDepth));
        var end = view.TranslatePoint(new Point(screen.X, screen.Y), window)!.Value;
        Assert.Equal(start.X + 80, end.X, 1);
        Assert.Equal(start.Y + 40, end.Y, 1);
        Assert.Equal(depth, newDepth, 3);

        // A click on empty space selects as before: in 3D it does not move the handle.
        drags.Clear();
        var led = ScreenOf(view, window, 150);
        window.MouseDown(led, MouseButton.Left);
        window.MouseUp(led, MouseButton.Left);
        Assert.Empty(drags);
        Assert.Equal(150, view.SelectedIndex);
    }

    [AvaloniaFact]
    public void Handles_are_drawn()
    {
        var (_, view) = Show(new PointCloudView
        {
            Flat = true, Positions = Wall(),
            Handles = [new ViewHandle(new Vector3(0.5f, 0.5f, 0f), "Center", Rgb.White), new ViewHandle(new Vector3(float.NaN, 0, 0), "Ball 2", default)],
        });
        view.InvalidateVisual();
        RenderFrame(); // must not throw, also for a handle that is nowhere
    }

    [AvaloniaFact]
    public void Another_wall_is_framed_also_after_the_selected_point_was_pressed()
    {
        var (window, view) = Show(new PointCloudView
        {
            Flat = true, Positions = Wall(), SelectedIndex = 5, DragCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<PointDrag>(_ => { }),
        });
        var at = ScreenOf(view, window, 5);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        window.MouseWheel(new Point(400, 300), new Avalonia.Vector(0, 3));
        view.Positions = [.. Wall().Select(p => p * 3f + new Vector3(5, 0, 0))];
        AssertFramed(view);
    }

    [AvaloniaFact]
    public void On_the_flat_view_a_handle_in_front_of_the_wall_is_shown_and_dragged_on_the_wall()
    {
        var (window, view) = Show(new PointCloudView
        {
            Flat = true, Positions = Wall(), Handles = [new ViewHandle(new Vector3(0.5f, 0.5f, 0.5f), "Ball 1", Rgb.White)],
        });
        var drags = Drags(view);
        var start = ScreenOf(view, window, new Vector3(0.5f, 0.5f, 0f)); // where the wall is, not where perspective puts z = 0.5
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Avalonia.Vector(100, 0));
        window.MouseUp(start + new Avalonia.Vector(100, 0), MouseButton.Left);
        Assert.Equal(2, drags.Count);
        float metersPerPixel = view.Camera.Distance / view.Camera.Projection(800, 600).FocalLength;
        Assert.Equal(0.5f + 100 * metersPerPixel, drags[0].Position.X, 3);
        Assert.Equal((0.5f, 0.5f), (drags[0].Position.Y, drags[0].Position.Z));
    }

    [AvaloniaFact]
    public void A_balls_circle_is_as_big_as_the_ball_is_on_the_wall()
    {
        var (_, view) = Show(new PointCloudView
        {
            Flat = true, Positions = Wall(), Colors = new Rgb[231], Area = [.. Enumerable.Range(0, 231).Select(i => i < 50)],
            Handles = [new ViewHandle(new Vector3(0.5f, 0.5f, 0f), "Ball 1", Rgb.White, 0.3f, 0.1f), new ViewHandle(new Vector3(0.5f, 0.5f, 0f), "Ball 2", Rgb.White, float.NaN)],
        });
        var projection = view.Camera.Projection(800, 600);
        Assert.True(projection.Project(new Vector3(0.5f, 0.5f, 0f), out var middle, out _) & projection.Project(new Vector3(0.8f, 0.5f, 0f), out var edge, out _));
        Assert.Equal(edge.X - middle.X, view.PixelRadius(projection, new Vector3(0.5f, 0.5f, 0f), 0.3f), 1);
        Assert.Equal((edge.X - middle.X) * 0.8, view.PixelRadius(projection, new Vector3(0.5f, 0.5f, 0.18f), 0.3f), 1); // in front of the wall: where it cuts it
        Assert.Equal(0, view.PixelRadius(projection, new Vector3(0.5f, 0.5f, 0.4f), 0.3f)); // it does not reach the wall
        Assert.Equal(0, view.PixelRadius(projection, new Vector3(0.5f, 0.5f, 0f), float.NaN));
        Assert.Equal(0, view.PixelRadius(projection, new Vector3(0.5f, 0.5f, 0f), 0f));
    }

    [Fact]
    public void An_axis_label_stays_inside_the_view()
    {
        var label = new Size(50, 14);
        var view = new Size(400, 300);
        Assert.Equal(new Point(104, 94), PointCloudView.LabelAt(new Point(100, 100), label, view)); // room: right of the end
        Assert.Equal(new Point(350, 94), PointCloudView.LabelAt(new Point(390, 100), label, view)); // at the right edge: moved in
        Assert.Equal(new Point(104, 0), PointCloudView.LabelAt(new Point(100, 2), label, view));
        Assert.Equal(new Point(0, 0), PointCloudView.LabelAt(new Point(100, 100), label, new Size(20, 10))); // smaller than the label
    }
}
