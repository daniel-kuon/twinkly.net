using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Simulation;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

internal static class GuidedScanPresses
{
    /// <summary>Presses the button with this label, which must be there, and waits until its work is done.</summary>
    public static async Task Press(this GuidedScanViewModel guide, string label)
    {
        var action = guide.Others.Prepend(guide.Main).SingleOrDefault(a => a?.Label == label);
        Assert.True(action != null, $"No '{label}' in {guide.Phase}: {guide.Say} {guide.Note}");
        if (action.Command is IAsyncRelayCommand work) await work.ExecuteAsync(null);
        else action.Command.Execute(null);
    }
}

/// <summary>The scan as one process on the camera picture, with simulated lights and a simulated camera.</summary>
public sealed class GuidedScanTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-guided-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly List<OutputEngine> _engines = [];
    private readonly Workspace _ws;

    public GuidedScanTests() => _ws = Workspace.Open(_root);

    public async ValueTask DisposeAsync() // not blocking: a test that fails with the lights on would hang here instead of saying so
    {
        foreach (var e in _engines) await e.StopAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private async Task<(ScanPageViewModel Page, GuidedScanViewModel Guide)> Open(GapRig rig, FakeCameraSource camera)
    {
        if (!_ws.InstallationIds().Contains("a")) _ws.SaveInstallation("a", rig.Inst);
        var session = new DeviceSession((_, _) => rig.Lights, _time);
        var engine = new OutputEngine(session, _time, a => a());
        _engines.Add(engine);
        var settings = new AppSettings { LastInstallationId = "a" };
        var page = new ScanPageViewModel(new ScanViewModel(_ws, settings, camera, session, engine, a => a()) { HoldMs = 0, SettleTime = TimeSpan.Zero },
            new CorrectionViewModel(_ws, settings, engine, session, camera, a => a()) { GapFill = GapRig.Fast });
        page.Entered();
        Assert.Empty(rig.Device.SentFrames); // nothing lights before a button is pressed
        Assert.False(camera.IsRunning);
        await Task.Yield();
        return (page, page.Guided);
    }

    private Installation Saved => _ws.LoadInstallation("a");

    private static void AssertAllOff(GapRig rig, FakeCameraSource camera)
    {
        Assert.True(rig.Device.IsOff);
        Assert.False(camera.IsRunning);
    }

    [AvaloniaFact]
    public async Task A_scanned_wall_shows_its_lights_where_they_are_and_gets_its_missing_ones()
    {
        var rig = GapRig.Wall();
        var camera = rig.Camera();
        var (_, guide) = await Open(rig, camera);
        Assert.Contains("20 missing", guide.Say);

        await guide.Press("Start camera");

        Assert.Equal(GuidePhase.Check, guide.Phase);
        Assert.True(guide.ShowLights);
        Assert.All(guide.Lights!.Where(l => l.Status == LedStatus.Measured), l => Assert.True(Vector2.Distance(l.Pixel, rig.Pixels[0][l.Index]!.Value) < 2));

        await guide.Press("Find the missing LEDs");

        Assert.Equal(GuidePhase.Off, guide.Phase);
        Assert.StartsWith("Saved. 20 found by the app.", guide.Note);
        Assert.Empty(GapFillService.Gaps(Saved.Leds));
        Assert.All(rig.Gaps, g => Assert.True(Vector3.Distance(Saved.Leds[g].Position, rig.Truth[g]) <= rig.PixelSize));
        AssertAllOff(rig, camera);
    }

    [AvaloniaFact]
    public async Task What_the_app_does_not_find_is_asked_one_by_one()
    {
        var rig = GapRig.Wall();
        int[] hidden = [rig.Gaps[1], rig.Gaps[5], rig.Gaps[9]];
        foreach (int led in hidden) rig.Odd[led] = [];
        var camera = rig.Camera();
        var (_, guide) = await Open(rig, camera);
        await guide.Press("Start camera");
        await guide.Press("Find the missing LEDs");

        Assert.Equal(GuidePhase.Asking, guide.Phase);
        Assert.False(guide.ShowLights); // the picture is free for the blinking light
        Assert.StartsWith("1 of 3", guide.Note);
        Assert.DoesNotContain(guide.Others, a => a.Label == "Back"); // nothing before the first
        await guide.ClickCommand.ExecuteAsync(rig.Pixels[0][hidden[0]]!.Value);
        Assert.StartsWith("2 of 3", guide.Note);
        await guide.Press("Skip");
        Assert.StartsWith("3 of 3", guide.Note);
        await guide.Press("Back");
        Assert.StartsWith("2 of 3", guide.Note);
        await guide.Press("Skip");
        await guide.Press("Skip");

        Assert.Equal(GuidePhase.Off, guide.Phase);
        Assert.StartsWith("Saved. 17 found by the app, 1 placed by you, 2 skipped.", guide.Note);
        Assert.Equal(hidden[1..], GapFillService.Gaps(Saved.Leds));
        Assert.True(Vector3.Distance(Saved.Leds[hidden[0]].Position, rig.Truth[hidden[0]]) <= 2 * rig.PixelSize);
        AssertAllOff(rig, camera);
    }

    [AvaloniaFact]
    public async Task When_the_app_cannot_line_the_scan_up_the_user_moves_it_onto_the_lights()
    {
        var rig = GapRig.Wall();
        foreach (int led in Enumerable.Range(0, 120).Except(rig.Gaps)) rig.Odd[led] = []; // none of the known LEDs is seen
        var camera = rig.Camera();
        var (_, guide) = await Open(rig, camera);

        await guide.Press("Start camera");

        Assert.Equal(GuidePhase.LineUp, guide.Phase);
        Assert.True(guide.IsLiningUp);
        Assert.True(guide.ShowLights);
        Assert.Contains("camera", guide.Note); // why
        var before = guide.Lights!.ToDictionary(l => l.Index, l => l.Pixel);
        await guide.Press("Larger");
        Assert.True(Spread(guide) > Spread(before.Values));
        await guide.Press("Smaller");
        guide.MoveCommand.Execute(new Similarity2D(1, 0, new Vector2(10, -4)));
        Assert.True(Vector2.Distance(before[0] + new Vector2(10, -4), guide.Lights![0].Pixel) < 0.1f);

        // The user brings them onto the lights.
        var known = guide.Lights.Where(l => l.Status == LedStatus.Measured).ToArray();
        guide.MoveCommand.Execute(Similarity2D.Fit([.. known.Select(l => (l.Pixel, rig.Pixels[0][l.Index]!.Value))]));
        await guide.Press("They fit");
        Assert.Equal(GuidePhase.Check, guide.Phase);
        await guide.Press("Find the missing LEDs");

        Assert.Equal(GuidePhase.Off, guide.Phase);
        Assert.Empty(GapFillService.Gaps(Saved.Leds));
        Assert.All(rig.Gaps, g => Assert.True(Vector3.Distance(Saved.Leds[g].Position, rig.Truth[g]) <= 3 * rig.PixelSize));
        AssertAllOff(rig, camera);

        static float Spread(object of)
        {
            var at = of as IEnumerable<Vector2> ?? ((GuidedScanViewModel)of).Lights!.Select(l => l.Pixel);
            return at.Max(p => p.X) - at.Min(p => p.X);
        }
    }

    [AvaloniaFact]
    public async Task A_camera_that_was_not_pointed_at_the_lights_yet_can_be_tried_again()
    {
        var rig = GapRig.Wall();
        rig.Shift = new Vector2(5000, 0); // it looks elsewhere
        var camera = rig.Camera();
        var (_, guide) = await Open(rig, camera);
        await guide.Press("Start camera");
        Assert.Equal(GuidePhase.LineUp, guide.Phase);
        // Every LED lights, to point the camera at.
        for (int i = 0; i < 1000 && !(rig.Device is { IsOff: false, SentFrames.Count: > 0 } && rig.Device.SentFrames[^1].All(c => c != Rgb.Black)); i++)
        {
            _time.Advance(TimeSpan.FromSeconds(0.1));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
        Assert.False(rig.Device.IsOff);
        Assert.All(rig.Device.SentFrames[^1], c => Assert.NotEqual(Rgb.Black, c));

        rig.Shift = default;
        await guide.Press("Try again");
        Assert.Equal(GuidePhase.Check, guide.Phase);
        Assert.True(Vector2.Distance(guide.Lights![0].Pixel, rig.Pixels[0][0]!.Value) < 2);
        await guide.Press("Stop camera");
        AssertAllOff(rig, camera);
    }

    [AvaloniaFact]
    public async Task A_new_wall_goes_from_the_camera_to_saved_in_one_go()
    {
        var rig = GapRig.Wall();
        var device = rig.Inst.Devices.Single();
        _ws.SaveInstallation("a", Installation.CreateUnscanned([device]));
        rig.Odd[7] = []; // hidden from the camera
        var camera = rig.Camera();
        var (page, guide) = await Open(rig, camera);
        page.Scan.Mode = ScanMode.Wall2D;
        page.Scan.WallWidth = 1.44;

        await guide.Press("Start camera");
        Assert.Equal(GuidePhase.Aim, guide.Phase);
        Assert.True(guide.CanSetUp);
        await guide.Press("Start scan");
        Assert.Equal(GuidePhase.Check, guide.Phase);
        Assert.Contains("119 of 120 LEDs found, 1 missing", guide.Say);
        Assert.True(camera.IsRunning); // it goes on
        Assert.All(Saved.Leds, l => Assert.Equal(0, l.Confidence)); // not saved before the user has looked

        rig.Odd.Remove(7);
        await guide.Press("Find the missing LEDs");
        Assert.Equal(GuidePhase.Off, guide.Phase);
        Assert.Empty(GapFillService.Gaps(Saved.Leds));
        Assert.False(page.Scan.Unsaved);
        AssertAllOff(rig, camera);
    }

    [AvaloniaFact]
    public async Task Scanning_a_wall_again_keeps_every_position_and_adds_the_missing_ones()
    {
        var rig = GapRig.Wall();
        var camera = rig.Camera();
        var (_, guide) = await Open(rig, camera);
        var before = Saved.Leds.Select(l => l.Position).ToArray();
        await guide.Press("Start camera");
        rig.Shift = new Vector2(25, 12); // the camera was moved

        await guide.Press("Scan again");

        Assert.Equal("120 LEDs measured, 20 of them new. Saved.", guide.Note);
        Assert.Equal(GuidePhase.Check, guide.Phase);
        var after = Saved.Leds;
        Assert.All(Enumerable.Range(0, 120).Except(rig.Gaps), i => Assert.True(Vector3.Distance(before[i], after[i].Position) <= rig.PixelSize));
        Assert.All(rig.Gaps, g => Assert.True(Vector3.Distance(after[g].Position, rig.Truth[g]) <= 2 * rig.PixelSize));
        Assert.True(Vector2.Distance(guide.Lights![0].Pixel, rig.Pixels[0][0]!.Value + rig.Shift) < 2); // the circles follow
        await guide.Press("Stop camera");
        AssertAllOff(rig, camera);
    }

    [AvaloniaFact]
    public async Task Scanning_a_wall_again_moves_every_circle_to_where_its_light_is_now()
    {
        // The net hangs differently than at the first scan: nothing at the top, up to 24 pixels off at the bottom.
        var rig = GapRig.Wall();
        float top = rig.Pixels[0].Min(p => p!.Value.Y), bottom = rig.Pixels[0].Max(p => p!.Value.Y);
        rig.Pixels[0] = [.. rig.Pixels[0].Select(p => p + new Vector2(-10, 22) * MathF.Pow((p!.Value.Y - top) / (bottom - top), 2))];
        int[] hidden = [.. Enumerable.Range(0, 120).Except(rig.Gaps).GroupBy(i => (int)(rig.Pixels[0][i]!.Value.Y - top) / 60).Select(row => row.ElementAt(2))];
        foreach (int led in hidden) rig.Odd[led] = [];
        int byHand = hidden[^1];
        rig.Inst.Leds[byHand].Status = LedStatus.Manual;
        var camera = rig.Camera();
        var (_, guide) = await Open(rig, camera);
        await guide.Press("Start camera");
        float Off(int led) => Vector2.Distance(guide.Lights!.Single(l => l.Index == led).Pixel, rig.Pixels[0][led]!.Value);

        await guide.Press("Scan again");

        Assert.True(guide.Phase == GuidePhase.Check, $"{guide.Phase}: {guide.Note}");
        Assert.All(Enumerable.Range(0, 120).Except(hidden), i => Assert.True(Off(i) < 1.5f, $"LED {i}: {Off(i)} px"));
        Assert.All(Enumerable.Range(0, 120).Except(hidden), i => Assert.Equal(LedStatus.Measured, Saved.Leds[i].Status));
        // Those it did not see go along with their neighbours, and are not called measured where the net moved.
        Assert.All(hidden, i => Assert.True(Off(i) < 8, $"hidden LED {i}: {Off(i)} px"));
        Assert.Contains(hidden, i => Saved.Leds[i].Status == LedStatus.Uncertain);
        Assert.Equal(LedStatus.Manual, Saved.Leds[byHand].Status);

        foreach (int led in hidden) rig.Odd.Remove(led);
        await guide.Press("Find the missing LEDs");
        Assert.All(hidden.Where(i => i != byHand), i => Assert.Equal(LedStatus.Measured, Saved.Leds[i].Status));
        AssertAllOff(rig, camera);
    }

    [AvaloniaFact]
    public async Task A_circle_that_is_wrong_is_clicked_and_placed_again()
    {
        var rig = GapRig.Wall();
        rig.Inst.Leds[2].Position += new Vector3(0.06f, 0.06f, 0); // the scan got it wrong
        var camera = rig.Camera();
        var (_, guide) = await Open(rig, camera);
        await guide.Press("Start camera");

        await guide.ClickCommand.ExecuteAsync(guide.Lights!.Single(l => l.Index == 2).Pixel);
        Assert.Equal(GuidePhase.Asking, guide.Phase);
        await guide.ClickCommand.ExecuteAsync(rig.Pixels[0][2]!.Value);

        Assert.Equal(GuidePhase.Check, guide.Phase);
        Assert.True(Vector3.Distance(Saved.Leds[2].Position, rig.Truth[2]) <= 2 * rig.PixelSize);
        await guide.Press("Undo");
        Assert.Equal(rig.Inst.Leds[2].Position, Saved.Leds[2].Position);
        await guide.Press("Stop camera");
    }

    [AvaloniaFact]
    public async Task A_new_tree_is_scanned_side_by_side_and_then_checked()
    {
        const int leds = 120;
        var tree = SyntheticTree.Cone(leds);
        var device = new DeviceInfo("dev", "virtual", "x", "Tree", leds, ColorFormat.Rgb);
        var rig = new GapRig
        {
            Device = new VirtualDevice("dev", leds), Inst = Installation.CreateUnscanned([device]), Truth = tree.Positions, Size = (1280, 720), Gaps = [],
            Pixels = [.. SimCamera.Ring(8).Select((cam, c) => SyntheticObservations.Observe(tree, cam, 0, c + 1).ById)
                .Select(v => Enumerable.Range(0, leds).Select(i => v.TryGetValue(i, out var o) ? o.Pixel : (Vector2?)null).ToArray())],
        };
        var camera = rig.Camera();
        var (page, guide) = await Open(rig, camera);
        page.Scan.Mode = ScanMode.Tree3D;
        page.Scan.TreeHeight = 2;

        await guide.Press("Start camera");
        await guide.Press("Start scan");
        Assert.Equal(GuidePhase.Aim, guide.Phase); // one side is not enough
        Assert.False(guide.CanSetUp);
        for (rig.Position = 1; rig.Position < 8; rig.Position++) await guide.Press("Scan this side");
        rig.Position = 7;
        Assert.Equal(8, page.Scan.Stops.Count);
        await guide.Press("Enough sides");

        Assert.Equal(GuidePhase.Check, guide.Phase);
        Assert.True(guide.ShowLights);
        var seen = guide.Lights!.Where(l => l.Status == LedStatus.Measured && rig.Pixels[7][l.Index] != null).ToArray();
        Assert.True(seen.Length > leds / 4, $"{seen.Length}");
        Assert.All(seen, l => Assert.True(Vector2.Distance(l.Pixel, rig.Pixels[7][l.Index]!.Value) < 12, $"LED {l.Index}: {Vector2.Distance(l.Pixel, rig.Pixels[7][l.Index]!.Value)} px"));
        await guide.Press(guide.Main!.Label);
        while (guide.Phase == GuidePhase.Asking) await guide.Press("Skip");
        Assert.Equal(GuidePhase.Off, guide.Phase);
        Assert.Contains(Saved.Leds, l => l.Status == LedStatus.Measured);
        AssertAllOff(rig, camera);
    }

    /// <summary>Not a test: draws the guided scan, to look at.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_guided_scan</c>.</summary>
    [AvaloniaTheory, InlineData("off"), InlineData("check"), InlineData("lineup"), InlineData("asking"), InlineData("phone")]
    public async Task Screenshot_of_the_guided_scan(string name)
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshots.");
        var rig = GapRig.Wall();
        foreach (int led in rig.Gaps[..4]) rig.Odd[led] = [];
        foreach (int led in name == "lineup" ? Enumerable.Range(0, 120).Except(rig.Gaps) : []) rig.Odd[led] = [];
        var camera = rig.Camera();
        var (page, guide) = await Open(rig, camera);
        if (name != "off") await guide.Press("Start camera");
        if (name == "asking") await guide.Press("Find the missing LEDs");
        if (name == "lineup") foreach (int led in Enumerable.Range(0, 120).Except(rig.Gaps)) rig.Odd.Remove(led);
        var window = new Window { Width = name == "phone" ? 390 : 1300, Height = 844, Content = new ScanPageView { DataContext = page } };
        window.Show();
        if (name != "off") await camera.NextFrameAsync(TestContext.Current.CancellationToken);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        using (var frame = window.CaptureRenderedFrame())
#pragma warning disable CS0618 // the plain PNG save is all this needs
            frame!.Save(TestAppBuilder.ShotPath("2026-12-23-guided-scan", name + ".png"));
#pragma warning restore CS0618
        await page.LeaveAsync();
        window.Close();
    }

    [Fact]
    public void Camera_frames_keep_their_colours_and_turn_like_the_gray_picture()
    {
        // 4 x 2 pixels: left half red, right half blue, in the YUV a phone gives (JPEG range), colour samples interleaved.
        byte[] y = [76, 76, 29, 29, 76, 76, 29, 29], u = [85, 0, 255, 0], v = [255, 0, 107, 0];
        byte[] bgra = FrameOps.ToBgra(y, u, v, 4, 2, 4, 2);
        Assert.True(bgra[2] > 240 && bgra[0] < 20 && bgra[1] < 20, string.Join(' ', bgra[..4]));   // red
        Assert.True(bgra[8] > 240 && bgra[10] < 20 && bgra[9] < 20, string.Join(' ', bgra[8..12])); // blue

        byte[] gray = [1, 2, 3, 4, 5, 6];
        byte[] color = [.. gray.SelectMany(g => new byte[] { g, g, g, 255 })];
        foreach (int turn in new[] { 0, 90, 180, 270 })
            Assert.Equal(FrameOps.Rotate(new GrayImage(3, 2, gray), turn).Pixels, FrameOps.RotateBgra(color, 3, 2, turn).Where((_, i) => i % 4 == 0));
    }

    [Fact]
    public void A_place_moved_by_hand_shows_the_lights_moved_and_reads_clicks_back_the_same_way()
    {
        foreach (var (rig, name) in new[] { (GapRig.Wall(), "wall"), (GapRig.Tree(), "tree") })
        {
            var seen = Enumerable.Range(0, rig.Truth.Length).Where(i => rig.Pixels[0][i] != null && !rig.Gaps.Contains(i)).ToDictionary(i => i, i => rig.Pixels[0][i]!.Value);
            var fix = CameraFix.From(rig.Inst.Leds, rig.Inst.Mode, rig.Inst.Calibration, seen, rig.Size.Width, rig.Size.Height, out string? error);
            Assert.True(fix != null, $"{name}: {error}");
            var by = new Similarity2D(1.1f, 0.05f, new Vector2(12, -7));
            var moved = fix.Moved(by).Moved(Similarity2D.About(new Vector2(300, 200), 0.95f, -0.02f));
            Assert.True(moved.IsByHand);
            foreach (int led in seen.Keys.Take(20))
            {
                var was = fix.PixelOf(rig.Truth[led])!.Value;
                var now = moved.PixelOf(rig.Truth[led])!.Value;
                Assert.True(Vector2.Distance(Similarity2D.About(new Vector2(300, 200), 0.95f, -0.02f).Apply(by.Apply(was)), now) < 0.05f);
                var ray = moved.Ray(now);
                float off = moved.IsWall ? Vector2.Distance(new(ray.Origin.X, ray.Origin.Y), new(rig.Truth[led].X, rig.Truth[led].Y))
                    : Vector3.Cross(rig.Truth[led] - ray.Origin, Vector3.Normalize(ray.Direction)).Length();
                Assert.True(off < 0.01f, $"{name} LED {led}: {off} m");
            }
        }
    }

    [AvaloniaFact]
    public async Task Leaving_and_the_advanced_steps_switch_lights_and_camera_off()
    {
        var rig = GapRig.Wall();
        var camera = rig.Camera();
        var (page, guide) = await Open(rig, camera);
        await guide.Press("Start camera");
        Assert.True(camera.IsRunning);
        await page.LeaveAsync();
        AssertAllOff(rig, camera);
        Assert.Equal(GuidePhase.Off, guide.Phase);

        page.Entered();
        await guide.Press("Start camera");
        page.IsAdvanced = true;
        for (int i = 0; page.IsSwitching && i < 1000; i++) await Task.Delay(5, TestContext.Current.CancellationToken);
        AssertAllOff(rig, camera);
        Assert.False(page.Scan.KeepCamera);
        Assert.True(page.IsScanStep);
    }

    [AvaloniaFact]
    public void The_picture_grows_with_its_place_zooms_at_the_pointer_and_tells_a_click_from_a_drag()
    {
        List<Vector2> clicks = [];
        List<Similarity2D> moves = [];
        var view = new GrayImageView
        {
            Source = new GrayImage(100, 50, new byte[5000]) { Bgra = new byte[20000] },
            ClickCommand = new RelayCommand<Vector2>(clicks.Add), MoveCommand = new RelayCommand<Similarity2D>(moves.Add),
        };
        var window = new Window { Width = 400, Height = 300, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new Vector2(49.5f, 24.5f), view.PixelAt(new Point(200, 150)));
        Assert.Null(view.PixelAt(new Point(200, 20))); // beside the picture

        var at = new Point(300, 150);
        var under = view.PixelAt(at)!.Value;
        window.MouseWheel(at, new Avalonia.Vector(0, 3));
        Assert.True(Vector2.Distance(under, view.PixelAt(at)!.Value) < 0.01f);
        Assert.True(view.PixelAt(new Point(200, 150))!.Value.X > 55); // larger

        void Drag(Point from, Point to)
        {
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to);
            window.MouseUp(to, MouseButton.Left);
        }
        Drag(at, new Point(340, 150));
        Assert.Empty(clicks);
        Assert.True(Vector2.Distance(under, view.PixelAt(new Point(340, 150))!.Value) < 0.01f); // the picture came along
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Assert.Single(clicks);

        view.IsLiningUp = true;
        Drag(at, new Point(340, 150));
        Assert.Single(moves);
        Assert.True(moves[0].Translation.X > 0);
        window.MouseWheel(at, new Avalonia.Vector(0, 1));
        Assert.True(moves[1].Scale > 1);
        Assert.Single(clicks);
        window.Close();
    }
}
