using System.Diagnostics;
using System.Numerics;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.Core;
using LightShow.Effects;
using LightShow.Scanning;
using LightShow.Scanning.Simulation;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

public sealed class CorrectionTests : IDisposable
{
    private const int Leds = 8;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-correct-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly OutputEngine _engine;

    public CorrectionTests()
    {
        _ws = Workspace.Open(_root);
        // The corners of a box 2 m wide, 4 m high and 1 m deep; LED 3 was not seen well, LED 5 not at all.
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", Leds, ColorFormat.Rgb)]);
        for (int i = 0; i < Leds; i++)
            (inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence) = (new Vector3(i % 2 * 2, i / 2 % 2 * 4, i / 4), LedStatus.Measured, 0.9f);
        (inst.Leds[3].Status, inst.Leds[3].Confidence) = (LedStatus.Uncertain, 0.4f);
        (inst.Leds[5].Status, inst.Leds[5].Confidence) = (LedStatus.Interpolated, 0.3f);
        _ws.SaveInstallation("a", inst);
        _engine = new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a());
    }

    public void Dispose()
    {
        _engine.StopAsync().Wait();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private CorrectionViewModel Vm() => new(_ws, _settings, _engine, new DeviceSession((_, _) => _device, _time), post: a => a());
    private Led Stored(int i) => _ws.LoadInstallation("a").Leds[i];

    /// <summary>Lets frame times pass until the lights show exactly these LEDs lit.</summary>
    private async Task UntilLit(params int[] lit)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var last = _device.IsOff || _device.SentFrames.Count == 0 ? null : _device.SentFrames[^1];
            if (last != null && Enumerable.Range(0, Leds).Where(i => last[i] != Rgb.Black).SequenceEqual(lit)) return;
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"The lights never showed LEDs {string.Join(", ", lit)}.");
            _time.Advance(TimeSpan.FromSeconds(0.1));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void The_filter_lists_the_status_words_the_rows_use()
    {
        var vm = Vm();
        Assert.Equal(["All", "Needs a look", "Measured", "Uncertain", "Not seen", "By hand"], vm.Filters);
        foreach (var status in Enum.GetValues<LedStatus>())
        {
            vm.Filter = CorrectionViewModel.FilterText(status);
            Assert.All(vm.Rows, r => Assert.Contains($" · {CorrectionViewModel.StatusText(status)}, ", r.Text)); // the same word in the row
            Assert.Equal(_ws.LoadInstallation("a").Leds.Count(l => l.Status == status), vm.Rows.Count);
        }
        Assert.Equal(["measured", "uncertain", "not seen", "by hand"], Enum.GetValues<LedStatus>().Select(CorrectionViewModel.StatusText));
        Assert.Contains("1 not seen", vm.Summary);
    }

    [Fact]
    public void Led_rows_name_the_device_and_count_from_one()
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree string", 50, ColorFormat.Rgb)]);
        (inst.Leds[40].Status, inst.Leds[40].Confidence) = (LedStatus.Uncertain, 0.3f);
        _ws.SaveInstallation("a", inst);
        var vm = Vm();
        Assert.Equal("Tree string, LED 41", CorrectionViewModel.LedName(inst, inst.Leds[40].Ref));
        Assert.Equal("far, LED 1", CorrectionViewModel.LedName(inst, new LedRef("far", 0))); // not in the installation: its id
        Assert.Contains(vm.Rows, r => r.ToString() == "Tree string, LED 41 · uncertain, 30 % sure");
        vm.SelectedRow = vm.Rows.Single(r => r.Index == 40);
        Assert.StartsWith("Tree string, LED 41 · uncertain, 30 % sure", vm.SelectedText);
        vm.SelectedIndex = -1;
        Assert.Equal("Tap an LED in the 3D view or pick one from the list.", vm.SelectedText);
        _ws.SaveInstallation("a", new Installation { Devices = inst.Devices, Leds = inst.Leds, Mode = ScanMode.Wall2D });
        vm.Refresh();
        Assert.Equal("Tap an LED in the view or pick one from the list.", vm.SelectedText);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void On_a_wall_the_check_step_hides_the_automatic_check_and_depth_buttons()
    {
        var vm = Vm();
        vm.IsCheckStep = true;
        var window = new Avalonia.Controls.Window { Width = 1000, Height = 1200, Content = new CorrectionView { DataContext = vm } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        bool Shown(string text) => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.ContentControl>().Any(b => b.Content as string == text && b.IsEffectivelyVisible)
            || Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);
        Assert.True(Shown("Automatic check") && Shown("Capture and check") && Shown("Z−") && Shown("Z+")); // a tree

        var inst = _ws.LoadInstallation("a");
        _ws.SaveInstallation("a", new Installation { Devices = inst.Devices, Leds = inst.Leds, Mode = ScanMode.Wall2D });
        vm.Refresh();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(Shown("Automatic check") || Shown("Capture and check") || Shown("Z−") || Shown("Z+"));
        Assert.True(Shown("X−") && Shown("Y+"));
        window.Close();
    }

    [Fact]
    public void The_list_shows_what_needs_a_look_and_follows_the_filter()
    {
        var vm = Vm();
        Assert.Equal([3, 5], vm.Rows.Select(r => r.Index));
        Assert.Contains("1 uncertain", vm.Summary);
        Assert.Contains("1 not seen", vm.Summary);

        vm.Filter = "All";
        Assert.Equal(Leds, vm.Rows.Count);
        vm.SelectedRow = vm.Rows[6];
        Assert.Equal(6, vm.SelectedIndex);
        vm.SelectedIndex = 2; // a tap in the 3D view
        Assert.Equal(2, vm.SelectedRow!.Index);
    }

    [Fact]
    public void Every_correction_makes_the_led_manual_and_undo_restores_position_and_status()
    {
        var vm = Vm();
        var before = Stored(3).Position;
        Assert.False(vm.NudgeCommand.CanExecute("X+")); // nothing selected
        vm.SelectedIndex = 3;

        vm.Step = 0.5;
        vm.NudgeCommand.Execute("X+");
        Assert.Equal(before + new Vector3(0.5f, 0, 0), vm.Positions![3]);
        _settings.DisplayUnit = CoordinateUnit.Percent; // 10 % of the installation's height
        vm.Step = 10;
        vm.NudgeCommand.Execute("Y-");
        float height = vm.Positions.Max(p => p.Y) - vm.Positions.Min(p => p.Y);
        Assert.Equal(before.Y - height / 10, vm.Positions[3].Y, 4);

        vm.DragCommand.Execute(new PointDrag(new Vector3(0, 0, 0.1f), true));
        vm.DragCommand.Execute(new PointDrag(new Vector3(0, 0, 0.2f), false));
        var dragged = vm.Positions[3];
        Assert.Equal(before.Z + 0.3f, dragged.Z, 4);
        Assert.True(vm.IsDirty);
        Assert.DoesNotContain(vm.Rows, r => r.Index == 3); // no longer uncertain
        Assert.Equal(before, Stored(3).Position); // nothing saved yet

        vm.UndoCommand.Execute(null); // the whole drag
        Assert.Equal(dragged.Z - 0.3f, vm.Positions[3].Z, 4);
        vm.UndoCommand.Execute(null);
        vm.UndoCommand.Execute(null);
        Assert.Equal(before, vm.Positions[3]);
        Assert.Contains(vm.Rows, r => r.Index == 3 && r.Text.Contains("uncertain"));
        Assert.False(vm.UndoCommand.CanExecute(null));

        // LED 5 sits between 4 and 6 on the string.
        vm.SelectedIndex = 5;
        vm.InterpolateCommand.Execute(null);
        Assert.Equal((Stored(4).Position + Stored(6).Position) / 2, vm.Positions[5]);
        vm.SelectedIndex = 3;
        vm.MarkCorrectCommand.Execute(null);
        vm.SaveCommand.Execute(null);
        Assert.False(vm.IsDirty);
        Assert.Equal((before, LedStatus.Manual, 1f), (Stored(3).Position, Stored(3).Status, Stored(3).Confidence));
        Assert.Equal(LedStatus.Manual, Stored(5).Status);

        vm.UndoCommand.Execute(null);
        vm.UndoCommand.Execute(null);
        Assert.True(vm.IsDirty);
        vm.SaveCommand.Execute(null);
        Assert.Equal((LedStatus.Uncertain, 0.4f), (Stored(3).Status, Stored(3).Confidence));
        Assert.Equal((LedStatus.Interpolated, 0.3f, new Vector3(2, 0, 1)), (Stored(5).Status, Stored(5).Confidence, Stored(5).Position));
    }

    [Fact]
    public void Needs_a_look_counts_uncertain_and_interpolated()
    {
        var vm = Vm();
        Assert.Equal(2, vm.NeedsALook);
        vm.Filter = "All"; // whatever the list shows
        Assert.Equal(2, vm.NeedsALook);
        vm.SelectedIndex = 3;
        vm.MarkCorrectCommand.Execute(null);
        Assert.Equal(1, vm.NeedsALook);
        vm.UndoCommand.Execute(null);
        Assert.Equal(2, vm.NeedsALook);
    }

    [Fact]
    public void Place_strays_moves_far_leds_between_neighbours_in_one_undo_step()
    {
        _ws.SaveInstallation("line", TestScans.Line());
        _settings.LastInstallationId = "line";
        var vm = Vm();
        Led Led(int i) => _ws.LoadInstallation("line").Leds[i];

        vm.PlaceStraysCommand.Execute(null);

        Assert.Equal("1 stray LEDs put between their neighbours.", vm.Status);
        Assert.Equal(new Vector3(1, 0, 0), vm.Positions![10]);
        Assert.Equal(new Vector3(0.5f, 0.01f, 0), vm.Positions[5]); // near its neighbours: kept
        Assert.True(vm.IsDirty);
        Assert.Equal(new Vector3(1, 3, 0), Led(10).Position); // nothing saved yet
        vm.SaveCommand.Execute(null);
        Assert.Equal((new Vector3(1, 0, 0), LedStatus.Interpolated), (Led(10).Position, Led(10).Status)); // a guess still: red in the list
        Assert.True(Led(10).Confidence <= 0.3f);
        Assert.Equal((new Vector3(0.5f, 0.01f, 0), LedStatus.Uncertain, 0.4f), (Led(5).Position, Led(5).Status, Led(5).Confidence));
        Assert.Equal(2, vm.NeedsALook);

        vm.PlaceStraysCommand.Execute(null); // it is between them now
        Assert.Equal("No stray LEDs.", vm.Status);

        vm.UndoCommand.Execute(null);
        Assert.Equal(new Vector3(1, 3, 0), vm.Positions[10]);
        Assert.False(vm.UndoCommand.CanExecute(null)); // one step
        vm.SaveCommand.Execute(null);
        Assert.Equal((LedStatus.Uncertain, 0.4f), (Led(10).Status, Led(10).Confidence));
    }

    [Fact]
    public void A_stray_without_a_measured_led_on_both_sides_is_left_and_said()
    {
        var inst = TestScans.Line();
        (inst.Leds[19].Position, inst.Leds[19].Status, inst.Leds[19].Confidence) = (new Vector3(1.9f, 2, 0), LedStatus.Interpolated, 0.3f); // the end of the string
        _ws.SaveInstallation("line", inst);
        _settings.LastInstallationId = "line";
        var vm = Vm();

        vm.PlaceStraysCommand.Execute(null);

        Assert.Equal("1 stray LEDs put between their neighbours. 1 left: no measured LED on both sides.", vm.Status);
        Assert.Equal(new Vector3(1.9f, 2, 0), vm.Positions![19]);
        Assert.Equal(new Vector3(1, 0, 0), vm.Positions[10]);

        // The selected LED goes to the same place by "Interpolate from neighbours", as a correction by hand.
        vm.UndoCommand.Execute(null);
        vm.SelectedIndex = 10;
        vm.InterpolateCommand.Execute(null);
        Assert.Equal(new Vector3(1, 0, 0), vm.Positions[10]);
        vm.SelectedIndex = 19;
        vm.InterpolateCommand.Execute(null);
        Assert.StartsWith("There is no measured or corrected LED on both sides", vm.Status);
    }

    [Fact]
    public void Corrections_of_an_installation_that_was_deleted_do_not_bring_it_back()
    {
        var vm = Vm();
        vm.SelectedIndex = 3;
        vm.MarkCorrectCommand.Execute(null);
        var file = _ws.LoadInstallation("a");
        _ws.DeleteInstallation("a");

        vm.SaveCommand.Execute(null);
        Assert.Empty(_ws.InstallationIds());
        Assert.Equal("Not saved: the installation file is gone.", vm.Status);
        Assert.True(vm.IsDirty); // nothing is dropped behind the user's back
        Assert.True(vm.SaveCommand.CanExecute(null));

        // The file is back (it was only away for a moment): the corrections are saved after all.
        _ws.SaveInstallation("a", file);
        vm.SaveCommand.Execute(null);
        Assert.False(vm.IsDirty);
        Assert.Equal(LedStatus.Manual, Stored(3).Status);

        // Gone for good: reading the list again lets go of it, with what was not saved.
        vm.SelectedIndex = 5;
        vm.MarkCorrectCommand.Execute(null);
        _ws.DeleteInstallation("a");
        vm.Refresh();
        Assert.Empty(_ws.InstallationIds());
        Assert.Null(vm.Selected);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public void A_run_of_strays_in_one_wrong_spot_is_all_put_between_the_neighbours()
    {
        var inst = TestScans.Line();
        for (int i = 10; i <= 13; i++) (inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence) = (new Vector3(1, 3, 0), LedStatus.Uncertain, 0.4f);
        _ws.SaveInstallation("line", inst);
        _settings.LastInstallationId = "line";
        var vm = Vm();

        vm.PlaceStraysCommand.Execute(null);

        Assert.Equal("4 stray LEDs put between their neighbours.", vm.Status);
        for (int i = 10; i <= 13; i++) Assert.True(Vector3.Distance(new Vector3(i * 0.1f, 0, 0), vm.Positions![i]) < 1e-4f, $"LED {i} is at {vm.Positions[i]}");
        Assert.Equal(new Vector3(0.5f, 0.01f, 0), vm.Positions![5]);

        vm.UndoCommand.Execute(null); // one step, however many there were
        for (int i = 10; i <= 13; i++) Assert.Equal(new Vector3(1, 3, 0), vm.Positions[i]);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }

    [Fact]
    public void Too_few_measured_leds_to_judge_strays_is_said()
    {
        var vm = Vm(); // 8 LEDs: no usual distance between neighbours to go by
        vm.PlaceStraysCommand.Execute(null);
        Assert.Equal("Too few measured LEDs to find strays.", vm.Status);
        Assert.False(vm.IsDirty);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Put_strays_between_neighbours_is_on_the_correct_step_only()
    {
        var vm = Vm();
        var window = new Avalonia.Controls.Window { Width = 1000, Height = 900, Content = new CorrectionView { DataContext = vm } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var button = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Avalonia.Controls.Button>(),
            b => b.Content as string == "Put strays between neighbours");
        Assert.Same(vm.PlaceStraysCommand, button.Command);
        Assert.True(button.IsEffectivelyVisible);
        vm.IsCheckStep = true;
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.False(button.IsEffectivelyVisible);
    }

    [Fact]
    public async Task The_slice_lights_exactly_the_leds_inside_it_and_the_selected_led_blinks()
    {
        var vm = Vm();
        vm.Slice.Axis = SliceAxis.Y;
        vm.Slice.IsOn = true;
        (vm.Slice.Thickness, vm.Slice.Position) = (0.5, 4); // the top of the box
        Assert.Equal(new SlicePlane(SliceAxis.Y, 4, 0.5f), vm.Slice.Plane);
        Assert.Equal([2, 3, 6, 7], Enumerable.Range(0, Leds).Where(i => vm.Slice.Frame(1)![i] == Rgb.White));
        Assert.Empty(_device.SentFrames); // nothing on the real lights before the user asks
        Assert.Empty(_device.SolidColors);

        vm.OnLights = true;
        await UntilLit(2, 3, 6, 7);
        vm.Slice.Position = 0;
        await UntilLit(0, 1, 4, 5);

        _settings.DisplayUnit = CoordinateUnit.Percent; // the same slab, now in percent of the height
        Assert.Equal((0, 12.5, 100), (vm.Slice.Position, vm.Slice.Thickness, vm.Slice.Maximum));
        vm.Slice.Axis = SliceAxis.X;
        vm.Slice.Position = 100;
        Assert.Equal(2f, vm.Slice.Plane!.Value.Position);
        await UntilLit(1, 3, 5, 7);

        vm.Slice.IsOn = false;
        vm.SelectedIndex = 4; // identify: only this one, blinking
        await UntilLit(4);
        await UntilLit();
        await UntilLit(4);

        await vm.LeaveAsync();
        Assert.True(_device.IsOff);
        Assert.False(vm.OnLights);
    }

    [Fact]
    public async Task A_late_request_for_the_lights_after_leaving_lights_nothing()
    {
        var vm = Vm();
        await vm.LeaveAsync();

        vm.OnLights = true; // e.g. placing by camera that ended in the moment the screen was left
        vm.SelectedIndex = 3;
        for (int i = 0; i < 20; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(0.1));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
        Assert.False(_engine.IsRunning);
        Assert.Empty(_device.SentFrames);
        Assert.False(vm.OnLights); // the switch does not show what is not so

        vm.Entered(); // the screen shows again: the lights work as before
        vm.SelectedIndex = 3;
        vm.OnLights = true;
        await UntilLit(3);
        await vm.LeaveAsync();
        Assert.True(_device.IsOff);
    }

    [Fact]
    public void A_verification_stop_flags_the_led_that_moved()
    {
        var tree = SyntheticTree.Cone();
        var inst = Installation.CreateUnscanned([new DeviceInfo("tree", "virtual", "tree", "Tree", tree.Positions.Length, ColorFormat.Rgb)]);
        for (int i = 0; i < inst.Leds.Count; i++)
            (inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence) = (tree.Positions[i], LedStatus.Measured, 1f);
        inst.Calibration = new ScanCalibration(1000, 0, 1280, 720, 8);
        _ws.SaveInstallation("tree", inst);
        _ws.SaveInstallation("wall", new Installation { Devices = inst.Devices, Leds = inst.Leds, Mode = ScanMode.Wall2D });
        _settings.LastInstallationId = "tree";
        var vm = Vm();
        vm.Filter = "Uncertain";
        Assert.True(vm.Verification.IsAvailable);

        // A viewpoint the scan did not use; someone bumped the tree and one LED hangs 15 cm lower.
        var cam = SimCamera.LookAt(new Vector3(1.6f, 1.7f, 1.6f), new Vector3(0, 1, 0), 1000, 1280, 720);
        var visible = SyntheticObservations.Observe(tree, cam, 0, seed: 1).ById.Where(kv => kv.Value.Pixel.Y < 720 - 150).Select(kv => kv.Key).Order().ToArray();
        int moved = visible[visible.Length / 2];
        var positions = (Vector3[])tree.Positions.Clone();
        positions[moved] -= new Vector3(0, 0.15f, 0);

        vm.Verification.Check(SyntheticObservations.Observe(tree, cam, 0.5, seed: 7));
        Assert.Empty(vm.Verification.Issues);
        Assert.Empty(vm.Rows);

        vm.Verification.Check(SyntheticObservations.Observe(tree with { Positions = positions }, cam, 0.5, seed: 7));
        Assert.Equal([moved], vm.Verification.Issues.Select(i => i.Index));
        Assert.Matches(@"^Tree, LED \d+: \d+ px off$", vm.Verification.Issues[0].Text);
        Assert.Equal([moved], vm.Rows.Select(r => r.Index)); // marked uncertain
        vm.Verification.SelectedIssue = vm.Verification.Issues[0];
        Assert.Equal(moved, vm.SelectedIndex);
        vm.UndoCommand.Execute(null);
        Assert.Empty(vm.Rows);

        // A picture of another shape is another camera: say so instead of flagging everything.
        vm.Verification.Check(SyntheticObservations.Observe(tree with { Positions = positions }, cam, 0.5, seed: 7) with { Width = 720, Height = 1280 });
        Assert.Empty(vm.Verification.Issues);
        Assert.Contains("1280 x 720", vm.Verification.Status);

        vm.Selected = vm.Installations.Single(i => i.Id == "wall");
        Assert.False(vm.Verification.IsAvailable);
        Assert.Contains("wall", vm.Verification.Unavailable);
        vm.Verification.Check(SyntheticObservations.Observe(tree with { Positions = positions }, cam, 0.5, seed: 7));
        Assert.Empty(vm.Verification.Issues);
    }

    [Fact]
    public async Task Opening_another_installation_cancels_a_verification_capture_and_nothing_of_it_is_applied()
    {
        foreach (string id in new[] { "one", "two" })
        {
            var inst = _ws.LoadInstallation("a");
            inst.Calibration = new ScanCalibration(600, 0, 640, 480, 8);
            _ws.SaveInstallation(id, inst);
        }
        _settings.LastInstallationId = "one";
        var codes = CodeBook.Create(Leds);
        var camera = new Platform.FakeCameraSource(_device, Platform.FakeCameraSource.WallFrames(Leds, codes), codes);
        var vm = new CorrectionViewModel(_ws, _settings, _engine, new DeviceSession((_, _) => _device, _time), camera, post: a => a());
        Assert.True(vm.Verification.IsAvailable);

        var capture = vm.Verification.CaptureCommand.ExecuteAsync(null); // lights on, then 1.5 s for the camera to settle
        Assert.False(capture.IsCompleted);
        vm.Selected = vm.Installations.Single(i => i.Id == "two");
        await capture.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Contains("Cancelled", vm.Verification.Status);
        Assert.Empty(vm.Verification.Issues);
        Assert.False(vm.IsDirty);
        Assert.True(_device.IsOff);
        Assert.False(camera.IsRunning);
    }

    private (CorrectionViewModel Vm, OutputEngine Engine, TaskCompletionSource Gate) ConnectingVm()
    {
        var gate = new TaskCompletionSource();
        var slow = new FlakyDevice(_device) { ConnectGate = gate.Task };
        var engine = new OutputEngine(new DeviceSession((_, _) => slow, _time), _time, a => a());
        var vm = new CorrectionViewModel(_ws, _settings, engine, new DeviceSession((_, _) => slow, _time), post: a => a());
        vm.Slice.IsOn = true;
        vm.OnLights = true; // the output starts and waits for the device
        return (vm, engine, gate);
    }

    [Fact]
    public async Task Leaving_while_the_lights_are_connecting_cancels_that_start_and_no_frame_follows()
    {
        var ct = TestContext.Current.CancellationToken;
        var (vm, engine, gate) = ConnectingVm();

        await vm.LeaveAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
        gate.SetResult();
        for (int i = 0; i < 10; i++) { _time.Advance(TimeSpan.FromSeconds(0.1)); await Task.Delay(5, ct); }

        Assert.Empty(_device.SentFrames);
        Assert.False(engine.IsRunning);
    }

    [Fact]
    public async Task A_start_that_is_cancelled_by_a_stop_is_not_reported_as_unreachable_lights()
    {
        var ct = TestContext.Current.CancellationToken;
        var (vm, engine, gate) = ConnectingVm();

        await engine.StopAsync(); // e.g. another screen
        for (int i = 0; i < 20 && vm.OnLights; i++) await Task.Delay(10, ct);
        gate.SetResult();

        Assert.DoesNotContain("could not be reached", vm.Status);
        Assert.DoesNotContain("canceled", vm.Status);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Dragging_the_selected_led_in_the_3d_view_moves_it_in_the_screen_plane_as_one_undo_step()
    {
        var vm = Vm();
        var view = new CorrectionView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 1000, Height = 700, Content = view };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var cloud = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).OfType<PointCloudView>().Single();
        Avalonia.Point ScreenOf(int index)
        {
            Assert.True(cloud.Camera.Projection((float)cloud.Bounds.Width, (float)cloud.Bounds.Height).Project(vm.Positions![index], out var p, out _));
            return Avalonia.VisualExtensions.TranslatePoint(cloud, new Avalonia.Point(p.X, p.Y), window)!.Value;
        }

        var start = ScreenOf(3);
        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, start, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, start, Avalonia.Input.MouseButton.Left); // a tap selects
        Assert.Equal(3, vm.SelectedIndex);
        var (camera, before) = (cloud.Camera, vm.Positions![3]);

        Avalonia.Headless.HeadlessWindowExtensions.MouseDown(window, start, Avalonia.Input.MouseButton.Left);
        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, start + new Avalonia.Vector(30, 0));
        Avalonia.Headless.HeadlessWindowExtensions.MouseMove(window, start + new Avalonia.Vector(60, -20));
        Avalonia.Headless.HeadlessWindowExtensions.MouseUp(window, start + new Avalonia.Vector(60, -20), Avalonia.Input.MouseButton.Left);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Equal(camera, cloud.Camera); // no orbit
        Assert.NotEqual(before, vm.Positions![3]);
        var now = ScreenOf(3); // the LED followed the pointer
        Assert.Equal(start.X + 60, now.X, 0.5);
        Assert.Equal(start.Y - 20, now.Y, 0.5);
        vm.UndoCommand.Execute(null);
        Assert.Equal(before, vm.Positions[3]);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }

    /// <summary>Sweeps a slice through a real device and blinks one LED, a few seconds in all. Skipped unless
    /// LIGHTSHOW_TWINKLY_IP is set. Leaves the device off.</summary>
    [Fact]
    public async Task Hardware_sweeps_a_slice_and_blinks_an_led_and_leaves_the_lights_off()
    {
        string? ip = Environment.GetEnvironmentVariable("LIGHTSHOW_TWINKLY_IP");
        Assert.SkipWhen(string.IsNullOrEmpty(ip), "LIGHTSHOW_TWINKLY_IP is not set.");
        var ct = TestContext.Current.CancellationToken;
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        await using var session = new DeviceSession((_, address) => new Twinkly.TwinklyDevice(address, http));
        var device = await session.ConnectAsync("twinkly", ip!, ct: ct);
        var engine = new OutputEngine(session, post: a => a());
        // No scan needed: the LEDs in a row along Y, so the slice walks along the string.
        var inst = Installation.CreateUnscanned([new DeviceInfo(device.Id, "twinkly", ip!, device.Name, device.PixelCount, device.ColorFormat)]);
        for (int i = 0; i < inst.Leds.Count; i++)
            (inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence) = (new Vector3(0, i * 0.01f, 0), LedStatus.Measured, 1f);
        _ws.SaveInstallation("real", inst);
        _settings.LastInstallationId = "real";
        var vm = new CorrectionViewModel(_ws, _settings, engine, session, post: a => a());
        var statuses = new List<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Status)) lock (statuses) statuses.Add(vm.Status); };

        vm.Slice.IsOn = true;
        vm.OnLights = true;
        for (int step = 0; step <= 20; step++)
        {
            vm.Slice.Position = vm.Slice.Minimum + (vm.Slice.Maximum - vm.Slice.Minimum) * step / 20;
            await Task.Delay(200, ct);
        }
        Assert.True(engine.IsRunning, vm.Status);
        var output = engine.Outputs!.Values.Single();
        vm.Slice.IsOn = false;
        vm.SelectedIndex = inst.Leds.Count / 2;
        await Task.Delay(3000, ct);
        var blink = engine.Outputs!.Values.Single(); // leaving the slice stopped the output; the blink started it again
        string sent = $"{device.Name}: {device.PixelCount} LEDs; slice sent {output.FramesSent}, errors {output.ErrorCount}; blink sent {blink.FramesSent}, errors {blink.ErrorCount}";
        await vm.LeaveAsync();

        TestContext.Current.TestOutputHelper?.WriteLine($"{sent}; {engine.StatusText}; {string.Join(" | ", statuses)}");
        Assert.Equal("Stopped. The lights are off.", engine.StatusText);
        Assert.True(output.FramesSent > 15 && blink.FramesSent > 5, sent);
        Assert.Equal(0, output.ErrorCount + blink.ErrorCount);
    }
}
