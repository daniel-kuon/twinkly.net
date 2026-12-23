using System.Numerics;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Reconstruction;
using LightShow.Scanning.Simulation;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

using Rig = GapRig;

/// <summary>Filling the gaps of a scan and placing an LED by a click, on simulated lights seen by a simulated camera.</summary>
public sealed class GapFillTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-gaps-" + Guid.NewGuid().ToString("N"));
    private readonly List<OutputEngine> _engines = [];

    public void Dispose()
    {
        foreach (var e in _engines) e.StopAsync().Wait();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static GapFillService Fast => Rig.Fast;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AssertPlacedRight(Rig rig, GapFillResult result, float within)
    {
        foreach (var (led, p) in result.Placed)
            Assert.True(Vector3.Distance(p.Position, rig.Truth[led]) <= within, $"LED {led} is {Vector3.Distance(p.Position, rig.Truth[led])} m off.");
    }

    [Fact]
    public async Task Wall_gaps_are_measured_to_the_pixel_and_the_lights_are_off_afterwards()
    {
        var rig = Rig.Wall();
        var rays = new Dictionary<int, List<LedRay>>();

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), rays, ct: Ct);

        Assert.Null(result.Aborted);
        Assert.Equal(rig.Gaps, result.Placed.Keys.Order());
        Assert.Empty(result.Left);
        Assert.All(result.Placed.Values, p => Assert.True(p.Certain));
        AssertPlacedRight(rig, result, rig.PixelSize);
        Assert.True(rig.Device.IsOff);
        Assert.Empty(rig.Device.SolidColors); // full frames only
        Assert.Equal(LedStatus.Interpolated, rig.Inst.Leds[rig.Gaps[0]].Status); // applying is the caller's

        foreach (var (led, p) in result.Placed) GapFillService.Apply(rig.Inst.Leds[led], p);
        Assert.Empty(GapFillService.Gaps(rig.Inst.Leds));
        Assert.Equal((LedStatus.Measured, 1), (rig.Inst.Leds[rig.Gaps[0]].Status, rig.Inst.Leds[rig.Gaps[0]].Observations));
        Assert.Equal(0.7f, rig.Inst.Leds[rig.Gaps[0]].Confidence, 3);
        Assert.Empty(GapFillService.AwayFromNeighbours(rig.Inst.Leds, rig.Gaps, 1.6f));
    }

    [Fact]
    public async Task A_light_that_is_not_clearly_the_led_is_left_for_the_user()
    {
        var rig = Rig.Wall();
        Vector2 P(int led) => rig.Pixels[0][led]!.Value;
        int twice = rig.Gaps[1], onAnother = rig.Gaps[4], hidden = rig.Gaps[8], sameA = rig.Gaps[12], sameB = rig.Gaps[15], dark = rig.Gaps[18];
        rig.Odd[twice] = [P(twice), P(twice) + new Vector2(60, 20)];          // the LED and its reflection, as bright
        rig.Odd[onAnother] = [P(onAnother - 2) + new Vector2(1, 0)];           // shows where a measured LED is
        rig.Odd[hidden] = [P(hidden) + new Vector2(150, 90)];                  // only its reflection, far from its neighbours
        rig.Odd[sameA] = rig.Odd[sameB] = [(P(sameA) + P(sameB)) / 2 + new Vector2(9, 7)]; // two LEDs showing as one light
        rig.Odd[dark] = [];                                                    // not seen at all

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), ct: Ct);

        Assert.Null(result.Aborted);
        Assert.Equal(new[] { twice, onAnother, hidden, sameA, sameB, dark }.Order(), result.Left.Order());
        Assert.Equal(rig.Gaps.Length - 6, result.Placed.Count);
        AssertPlacedRight(rig, result, rig.PixelSize); // and none of the others is put in a wrong place
        Assert.Contains("6 left (", result.Summary);
        Assert.Equal(("not seen", "not clear which light"), (result.Why[dark], result.Why[twice]));
        Assert.All(new[] { hidden, onAnother, sameA, sameB }, led => Assert.Equal("away from their neighbours", result.Why[led]));
    }

    [Fact]
    public async Task On_a_wall_an_led_in_front_of_another_and_one_that_only_glows_are_found()
    {
        var rig = Rig.Wall();
        int crossing = rig.Gaps[4], faint = rig.Gaps[8];
        int below = Enumerable.Range(0, 120).Except(rig.Gaps).Where(i => Math.Abs(i - crossing) > 2).MinBy(i => Vector3.Distance(rig.Truth[i], rig.Truth[crossing]));
        rig.Inst.Leds[below].Position = rig.Truth[below] = rig.Truth[crossing]; // the net was pushed together there
        rig.Pixels[0][below] = rig.Pixels[0][crossing];
        var camera = new FakeCameraSource([rig.Device], lit =>
        {
            var picture = SyntheticFrames.Lit(rig.Size.Width, rig.Size.Height, Enumerable.Range(0, lit.Count).Where(i => lit[i] && i != faint).Select(i => rig.Pixels[0][i]!.Value));
            if (lit[faint])
                for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++) picture.Pixels[((int)MathF.Round(rig.Pixels[0][faint]!.Value.Y) + y) * picture.Width + (int)MathF.Round(rig.Pixels[0][faint]!.Value.X) + x] += 30;
            return picture;
        });

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, camera, new Dictionary<int, List<LedRay>>(), ct: Ct);

        Assert.True(result.Left.Count == 0, result.Summary);
        AssertPlacedRight(rig, result, 1.5f * rig.PixelSize);
    }

    /// <summary>As measured in a real room: an LED sums up to 200 to 4000 in the picture, somebody who moves to 27000, and
    /// the edges of a bright sign to 2800 when the picture has drifted by one pixel since the dark picture.</summary>
    [Fact]
    public async Task Leds_are_found_while_somebody_moves_in_the_picture_and_the_picture_drifts()
    {
        var rig = Rig.Wall();
        int hidden = rig.Gaps[7], shots = 0;
        rig.Odd[hidden] = [];
        var camera = new FakeCameraSource([rig.Device], lit =>
        {
            var picture = SyntheticFrames.Lit(rig.Size.Width, rig.Size.Height, Enumerable.Range(0, lit.Count).Where(i => lit[i] && !rig.Odd.ContainsKey(i)).Select(i => rig.Pixels[0][i]!.Value));
            int n = Interlocked.Increment(ref shots);
            void Add(int left, int top, int width, int height, int by)
            {
                for (int y = top; y < Math.Min(top + height, picture.Height); y++)
                    for (int x = left; x < left + width; x++) picture.Pixels[y * picture.Width + x] = (byte)Math.Min(255, picture.Pixels[y * picture.Width + x] + by);
            }
            if (n % 5 < 2) Add(10 + n * 37 % 90, 430, 20, 26, 76);                    // somebody in the lower left corner, now and then
            for (int stripe = 0; stripe < 4; stripe++) Add(200 + 22 * stripe + n / 25 % 2, 3, 8, 22, 120); // the sign
            return picture;
        });

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, camera, new Dictionary<int, List<LedRay>>(), ct: Ct);

        Assert.Null(result.Aborted);
        Assert.True(result.Left is [var only] && only == hidden, result.Summary);
        AssertPlacedRight(rig, result, rig.PixelSize);
    }

    [Fact]
    public async Task A_camera_that_moves_a_little_during_the_pass_is_followed()
    {
        var rig = Rig.Wall();
        var moved = new List<string>();

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), s =>
        {
            if (s.StartsWith("Looking for LED 5 ")) rig.Shift = new Vector2(6, -4); // in the middle of the first ten
            if (s.Contains("moved")) moved.Add(s);
        }, Ct);

        Assert.Null(result.Aborted);
        Assert.Single(moved);
        Assert.Equal(rig.Gaps, result.Placed.Keys.Order());
        AssertPlacedRight(rig, result, rig.PixelSize);
    }

    [Fact]
    public async Task A_camera_that_moves_far_ends_the_pass_and_keeps_what_was_measured_before()
    {
        var rig = Rig.Wall();

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), s =>
        {
            if (s.StartsWith("Looking for LED 14 ")) rig.Shift = new Vector2(80, 50); // in the second ten
        }, Ct);

        Assert.Contains("camera moved", result.Aborted);
        Assert.Equal(rig.Gaps[..10], result.Placed.Keys.Order());
        Assert.Equal(rig.Gaps[10..], result.Left);
        AssertPlacedRight(rig, result, rig.PixelSize);
        Assert.True(rig.Device.IsOff);
    }

    [Fact]
    public async Task A_cancelled_pass_switches_the_lights_off()
    {
        var rig = Rig.Wall();
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), s =>
        {
            if (s.StartsWith("Looking for LED 3 ")) cancel.Cancel();
        }, cancel.Token));

        Assert.True(rig.Device.IsOff);
    }

    [Fact]
    public async Task Lights_that_stop_answering_late_in_the_pass_end_it_and_keep_what_was_measured_before()
    {
        var rig = Rig.Wall();

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), s =>
        {
            if (s.StartsWith("Looking for LED 14 ")) rig.Lights.SendFails = true; // in the second ten
        }, Ct);

        Assert.Contains("Sending to the lights failed", result.Aborted);
        Assert.Equal(rig.Gaps[..10], result.Placed.Keys.Order());
        Assert.Equal(rig.Gaps[10..], result.Left);
        AssertPlacedRight(rig, result, rig.PixelSize);
        Assert.True(rig.Device.IsOff);
    }

    [Fact]
    public async Task A_failed_switch_off_is_tried_once_more_and_said_if_that_fails_too()
    {
        var rig = Rig.Wall();
        var service = Fast;
        rig.Lights.OffFailures = 1;

        await service.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), ct: Ct);

        Assert.True(rig.Device.IsOff); // the second try worked
        Assert.Equal("", service.TakeOffWarning());

        rig.Lights.OffFailures = 2;
        await service.LocateAsync(rig.Inst, rig.Devices, rig.Camera(), ct: Ct);

        Assert.False(rig.Device.IsOff);
        Assert.Contains("may still be on", service.TakeOffWarning());
        Assert.Equal("", service.TakeOffWarning()); // said once
    }

    [Fact]
    public async Task Lights_that_hang_in_a_send_are_not_switched_off_over_it_and_that_is_said()
    {
        var rig = Rig.Wall();
        var service = Fast;
        var gate = new TaskCompletionSource();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var pass = service.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), s =>
        {
            if (s.StartsWith("Looking for LED 3 ")) rig.Lights.SendGate = gate.Task;
        }, cancel.Token);
        await rig.Lights.Hung.WaitAsync(Ct);
        cancel.Cancel();

        // Real time: the router waits twice DeviceOutput.StopGrace for the send.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(0, Volatile.Read(ref rig.Lights.OffCalls)); // not while it is inside the send
        Assert.Contains("may still be on", service.TakeOffWarning());
        gate.SetResult();
    }

    [Fact]
    public async Task Correct_screen_says_when_the_lights_may_still_be_on()
    {
        var rig = Rig.Wall();
        var (vm, _) = Correct(rig, rig.Camera());
        rig.Lights.OffFailures = 2;

        await vm.FillGapsCommand.ExecuteAsync(null);

        Assert.StartsWith("20 LEDs placed.", vm.Status);
        Assert.Contains("lights may still be on", vm.Status);
        Assert.Contains("Devices", vm.Status);

        rig.Lights.OffFailures = 2;
        await vm.LocateCameraCommand.ExecuteAsync(null);
        Assert.Contains("lights may still be on", vm.Status);
        await vm.LeaveAsync();
    }

    [Fact]
    public async Task Tree_sight_lines_that_do_not_agree_place_nothing_and_only_the_new_one_is_kept()
    {
        var rig = Rig.Tree();
        int led = rig.Gaps[2];
        // An earlier pass from elsewhere saw another light for this LED.
        var stale = new LedRay(new Vector3(0, 1, 4), Vector3.Normalize(rig.Truth[led] + new Vector3(0, 0.3f, 0) - new Vector3(0, 1, 4)));
        var rays = new Dictionary<int, List<LedRay>> { [led] = [stale] };

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), rays, ct: Ct);

        Assert.DoesNotContain(led, result.Placed.Keys);
        Assert.Equal("sightings do not agree", result.Why[led]);
        Assert.NotEqual(stale, Assert.Single(rays[led]));
    }

    [Fact]
    public async Task Too_few_known_leds_in_the_picture_says_so_and_places_nothing()
    {
        var rig = Rig.Wall();
        for (int i = 0; i < rig.Inst.Leds.Count; i++)
            if (!rig.Gaps.Contains(i)) rig.Odd[i] = []; // the camera looks elsewhere

        var result = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), new Dictionary<int, List<LedRay>>(), ct: Ct);

        Assert.Contains("Only 0 LEDs with a known position were seen", result.Aborted);
        Assert.Empty(result.Placed);
        Assert.True(rig.Device.IsOff);
    }

    [Fact]
    public async Task Tree_gaps_seen_from_one_side_are_guessed_and_from_two_sides_measured_within_2_cm()
    {
        var rig = Rig.Tree();
        var rays = new Dictionary<int, List<LedRay>>();

        var first = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), rays, ct: Ct);

        Assert.Null(first.Aborted);
        Assert.Equal(rig.Gaps, first.Placed.Keys.Order());
        Assert.All(first.Placed.Values, p => Assert.False(p.Certain));
        AssertPlacedRight(rig, first, 0.25f); // on the line of sight, at about its neighbours' distance
        foreach (var (led, p) in first.Placed) GapFillService.Apply(rig.Inst.Leds[led], p);
        Assert.All(rig.Gaps, g => Assert.Equal(LedStatus.Uncertain, rig.Inst.Leds[g].Status));

        rig.Position = 1; // the camera was carried on around the tree
        var second = await Fast.FillAsync(rig.Inst, rig.Devices, rig.Camera(), rays, ct: Ct);

        Assert.Null(second.Aborted);
        Assert.Equal(rig.Gaps, second.Placed.Keys.Order());
        Assert.All(second.Placed.Values, p => Assert.True(p is { Certain: true, Sightings: 2 }));
        AssertPlacedRight(rig, second, 0.02f);
        foreach (var (led, p) in second.Placed) GapFillService.Apply(rig.Inst.Leds[led], p);
        Assert.All(rig.Gaps, g => Assert.Equal((LedStatus.Measured, 2), (rig.Inst.Leds[g].Status, rig.Inst.Leds[g].Observations)));
        Assert.True(rig.Device.IsOff);
    }

    // ---- The screens ----

    private (CorrectionViewModel Vm, Workspace Ws) Correct(Rig rig, FakeCameraSource camera)
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("a", rig.Inst);
        var time = new FakeTimeProvider();
        var session = new DeviceSession((_, _) => rig.Lights, time);
        var engine = new OutputEngine(session, time, a => a());
        _engines.Add(engine);
        return (new CorrectionViewModel(ws, new AppSettings(), engine, session, camera, a => a()) { GapFill = Fast }, ws);
    }

    [Fact]
    public async Task Correct_screen_fills_the_gaps_as_one_step_that_undo_takes_back()
    {
        var rig = Rig.Wall();
        var camera = rig.Camera();
        var (vm, ws) = Correct(rig, camera);
        Assert.Contains("20 not seen", vm.Summary);

        await vm.FillGapsCommand.ExecuteAsync(null);

        Assert.StartsWith("20 LEDs placed.", vm.Status);
        Assert.DoesNotContain("not seen", vm.Summary);
        Assert.True(vm.IsDirty);
        Assert.False(camera.IsRunning); // started for the pass, stopped after it
        Assert.True(rig.Device.IsOff);
        vm.SaveCommand.Execute(null);
        Assert.All(rig.Gaps, g => Assert.True(Vector3.Distance(ws.LoadInstallation("a").Leds[g].Position, rig.Truth[g]) <= rig.PixelSize));

        vm.UndoCommand.Execute(null);
        Assert.Contains("20 not seen", vm.Summary);
    }

    [Fact]
    public async Task A_click_in_the_camera_picture_places_the_selected_wall_led_by_hand()
    {
        var rig = Rig.Wall();
        var camera = rig.Camera();
        var (vm, ws) = Correct(rig, camera);
        int led = rig.Gaps[7];
        Assert.False(vm.PlaceClickCommand.CanExecute(rig.Pixels[0][led]!.Value)); // the camera's place is not known yet
        vm.SelectedIndex = led;

        await vm.LocateCameraCommand.ExecuteAsync(null);

        Assert.True(vm.IsPlacing, vm.Status);
        Assert.True(vm.OnLights); // the LED blinks
        await camera.NextFrameAsync(Ct);
        Assert.NotNull(vm.CameraImage);
        vm.PlaceClickCommand.Execute(rig.Pixels[0][led]!.Value + new Vector2(0.4f, -0.3f)); // a click is not exact

        Assert.Equal("Placed.", vm.Status);
        Assert.Equal(rig.Gaps[8], vm.SelectedIndex); // on to the next gap
        vm.SaveCommand.Execute(null);
        var placed = ws.LoadInstallation("a").Leds[led];
        Assert.Equal(LedStatus.Manual, placed.Status);
        Assert.True(Vector3.Distance(placed.Position, rig.Truth[led]) <= rig.PixelSize);

        vm.UndoCommand.Execute(null);
        vm.SaveCommand.Execute(null);
        Assert.Equal(LedStatus.Interpolated, ws.LoadInstallation("a").Leds[led].Status);

        vm.StopPlacingCommand.Execute(null);
        Assert.False(vm.IsPlacing);
        Assert.Null(vm.CameraImage);
        await vm.LeaveAsync();
        Assert.False(camera.IsRunning);
    }

    [Fact]
    public async Task A_tree_led_is_placed_by_clicks_from_two_sides_or_roughly_from_one()
    {
        var rig = Rig.Tree();
        var (vm, ws) = Correct(rig, rig.Camera());
        int led = rig.Gaps[3], rough = rig.Gaps[5];
        Assert.True(vm.IsTree);

        vm.SelectedIndex = led;
        await vm.LocateCameraCommand.ExecuteAsync(null);
        Assert.True(vm.IsPlacing, vm.Status);
        vm.PlaceClickCommand.Execute(rig.Pixels[0][led]!.Value);
        Assert.StartsWith("Noted.", vm.Status);
        Assert.False(vm.IsDirty);

        vm.SelectedIndex = rough;
        vm.PlaceByDepthCommand.Execute(null);
        Assert.StartsWith("Click the LED", vm.Status);
        vm.PlaceClickCommand.Execute(rig.Pixels[0][rough]!.Value);
        vm.PlaceByDepthCommand.Execute(null);
        Assert.Equal("Placed roughly (uncertain).", vm.Status);

        rig.Position = 1; // the camera was carried on around the tree
        await vm.LocateCameraCommand.ExecuteAsync(null);
        vm.SelectedIndex = led;
        vm.PlaceClickCommand.Execute(rig.Pixels[1][led]!.Value);
        Assert.Equal("Placed.", vm.Status);

        vm.SaveCommand.Execute(null);
        var saved = ws.LoadInstallation("a");
        Assert.Equal(LedStatus.Manual, saved.Leds[led].Status);
        Assert.True(Vector3.Distance(saved.Leds[led].Position, rig.Truth[led]) <= 0.02f, $"{Vector3.Distance(saved.Leds[led].Position, rig.Truth[led])} m off");
        Assert.Equal(LedStatus.Uncertain, saved.Leds[rough].Status);
        Assert.True(Vector3.Distance(saved.Leds[rough].Position, rig.Truth[rough]) <= 0.25f);
        await vm.LeaveAsync();
    }

    [Fact]
    public async Task Finding_the_camera_again_forgets_the_old_place_also_when_it_fails()
    {
        var rig = Rig.Wall();
        var camera = rig.Camera();
        var (vm, _) = Correct(rig, camera);
        int led = rig.Gaps[7];
        vm.SelectedIndex = led;
        await vm.LocateCameraCommand.ExecuteAsync(null);
        Assert.True(vm.IsPlacing, vm.Status);
        await camera.NextFrameAsync(Ct);
        Assert.NotNull(vm.CameraImage);

        for (int i = 0; i < rig.Inst.Leds.Count; i++)
            if (!rig.Gaps.Contains(i)) rig.Odd[i] = []; // the camera was moved and looks elsewhere
        await vm.LocateCameraCommand.ExecuteAsync(null);

        Assert.Contains("Only 0 LEDs with a known position were seen", vm.Status);
        Assert.False(vm.IsPlacing); // a click must not be placed by where the camera stood before
        Assert.Null(vm.CameraImage);
        Assert.False(vm.PlaceClickCommand.CanExecute(rig.Pixels[0][led]!.Value));
        Assert.False(camera.IsRunning);
        await vm.LeaveAsync();
    }

    [Fact]
    public void Lines_of_sight_that_miss_each_other_place_nothing()
    {
        var leds = Rig.Tree().Inst.Leds;
        var target = new Vector3(0.1f, 1, 0.2f);
        LedRay From(Vector3 origin, Vector3 to) => new(origin, Vector3.Normalize(to - origin));
        LedRay a = From(new Vector3(3, 1, 0), target), b = From(new Vector3(0, 1, 3), target), off = From(new Vector3(0, 1, 3), target + new Vector3(0, 0.1f, 0));

        Assert.False(LedPlacer.Disagree([a, b]));
        Assert.True(LedPlacer.Place(leds, 5, [a, b], wall: false) is (var p, true) && Vector3.Distance(p, target) < 0.001f);
        Assert.True(LedPlacer.Disagree([a, off])); // 5 cm from each line
        Assert.Null(LedPlacer.Place(leds, 5, [a, off], wall: false));
        Assert.False(LedPlacer.Disagree([a])); // one line, or lines from the same side: nothing to disagree about
        Assert.False(LedPlacer.Disagree([a, a]));
    }

    [Fact]
    public async Task Tree_clicks_that_do_not_agree_are_not_placed_and_a_click_far_from_the_string_is_warned_about()
    {
        var rig = Rig.Tree();
        var (vm, _) = Correct(rig, rig.Camera());
        int led = rig.Gaps[3];
        vm.SelectedIndex = led;
        await vm.LocateCameraCommand.ExecuteAsync(null);
        vm.PlaceClickCommand.Execute(rig.Pixels[0][led]!.Value);
        Assert.StartsWith("Noted.", vm.Status);

        rig.Position = 1; // the camera was carried on around the tree
        await vm.LocateCameraCommand.ExecuteAsync(null);
        vm.SelectedIndex = led;
        vm.PlaceClickCommand.Execute(rig.Pixels[1][led]!.Value + new Vector2(0, 60)); // another light, below the LED
        Assert.StartsWith("The clicks do not agree", vm.Status);
        Assert.False(vm.IsDirty);

        // The earlier click was dropped with it: this click alone is one line of sight again.
        vm.PlaceClickCommand.Execute(rig.Pixels[1][led]!.Value);
        Assert.StartsWith("Noted.", vm.Status);

        // Both clicks on another LED far away on the tree: they agree, but not with where this LED's string runs.
        int far = Enumerable.Range(0, 300).Where(i => rig.Pixels[0][i] != null && rig.Pixels[1][i] != null)
            .MaxBy(i => Vector3.Distance(rig.Truth[i], rig.Truth[led]));
        vm.PlaceClickCommand.Execute(rig.Pixels[1][far]!.Value);
        Assert.StartsWith("Noted.", vm.Status);
        rig.Position = 0;
        await vm.LocateCameraCommand.ExecuteAsync(null);
        vm.SelectedIndex = led;
        vm.PlaceClickCommand.Execute(rig.Pixels[0][far]!.Value);
        Assert.StartsWith("Placed, but far from its neighbours", vm.Status);
        Assert.True(vm.IsDirty);
        Assert.Equal(led, vm.SelectedIndex); // stays selected, to be looked at
        await vm.LeaveAsync();
    }

    [Fact]
    public async Task Fill_gaps_ends_placing_by_camera_and_frees_the_camera_afterwards()
    {
        var rig = Rig.Wall();
        var camera = rig.Camera();
        var (vm, _) = Correct(rig, camera);
        await vm.LocateCameraCommand.ExecuteAsync(null);
        Assert.True(vm.IsPlacing, vm.Status);

        await vm.FillGapsCommand.ExecuteAsync(null);

        Assert.StartsWith("20 LEDs placed.", vm.Status);
        Assert.False(vm.IsPlacing);
        Assert.Null(vm.CameraImage);
        Assert.False(vm.OnLights);
        Assert.False(camera.IsRunning);
        Assert.True(rig.Device.IsOff);
    }

    [Fact]
    public async Task Leaving_the_screen_waits_for_a_running_pass_to_end()
    {
        var rig = Rig.Wall();
        var camera = rig.Camera();
        var (vm, _) = Correct(rig, camera);
        Task? leave = null;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.Status) && vm.Status.StartsWith("Looking for LED 3 ")) leave ??= vm.LeaveAsync();
        };

        var pass = vm.FillGapsCommand.ExecuteAsync(null);
        while (leave == null && !pass.IsCompleted) await Task.Delay(5, Ct);
        Assert.NotNull(leave);
        await leave;

        Assert.True(pass.IsCompleted);
        Assert.StartsWith("Cancelled.", vm.Status);
        Assert.False(vm.IsDirty);
        Assert.False(camera.IsRunning);
        Assert.True(rig.Device.IsOff);
    }
}
