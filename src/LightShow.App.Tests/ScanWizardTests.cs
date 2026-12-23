using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Tests;

public sealed class ScanWizardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-scan-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private static readonly DeviceSession NoDevices = new((_, _) => throw new InvalidOperationException("Demo mode must not touch real devices."));

    private static Installation TwoStrings() => Installation.CreateUnscanned(
    [
        new DeviceInfo("a", "virtual", "x", "Lower", 90, ColorFormat.Rgb), new DeviceInfo("b", "virtual", "y", "Upper", 70, ColorFormat.Rgb),
    ]);

    private static ScanViewModel Wizard(Workspace ws, ICameraSource? camera = null, DeviceSession? session = null, AppSettings? settings = null) =>
        new(ws, settings ?? new AppSettings(), camera, session ?? NoDevices, post: a => a()) { HoldMs = 0, SettleTime = TimeSpan.Zero };

    [Fact]
    public async Task Eight_demo_stops_around_the_tree_save_a_measured_installation_and_a_later_stop_solves_with_them()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("tree", TwoStrings());
        var vm = Wizard(ws);
        vm.Demo = true;
        vm.TreeHeight = 1.8;
        Assert.True(vm.IsTree);
        Assert.StartsWith("View 1 of about 8", vm.Guidance);
        Assert.False(vm.SaveCommand.CanExecute(null));

        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.Null(vm.Coverage); // one stop: nothing solved yet
        Assert.StartsWith("View 2 of about 8", vm.Guidance);
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.True(vm.HasResult, vm.Status);
        Assert.Contains(true, vm.Coverage!);
        Assert.Contains(false, vm.Coverage!); // two stops do not go around
        Assert.Equal(2, vm.Frustums!.Count);
        Assert.Contains("of 160 LEDs", vm.DecodedText);
        for (int i = 2; i < 8; i++) await vm.AddStopCommand.ExecuteAsync(null);

        Assert.Equal(8, vm.Stops.Count);
        Assert.All(vm.Stops, s => Assert.True(s is { Placed: true, Decoded: > 20 }, s.ToString()));
        Assert.All(vm.Coverage!, Assert.True);
        Assert.StartsWith("The tree is covered", vm.Guidance);
        Assert.NotNull(vm.Preview);
        Assert.Equal(LedStatus.Uncertain, ws.LoadInstallation("tree").Leds[0].Status); // nothing saved before Save

        await vm.SaveCommand.ExecuteAsync(null);
        var saved = ws.LoadInstallation("tree");
        Assert.True(saved.Leds.Count(l => l.Status == LedStatus.Measured) >= 0.8 * 160, vm.Status);
        Assert.Equal(TwoStrings().Leds.Select(l => l.Ref), saved.Leds.Select(l => l.Ref)); // both strings, ids in chain order
        Assert.Equal((ScanMode.Tree3D, 1.8f, false), (saved.Mode, saved.Height, saved.NeedsRescan));
        Assert.Equal(1.8f, saved.Leds.Max(l => l.Position.Y) - saved.Leds.Min(l => l.Position.Y), 1);
        Assert.Equal((1280, 720, 8), (saved.Calibration!.ImageWidth, saved.Calibration.ImageHeight, saved.Calibration.StopCount));
        Assert.InRange(saved.Calibration.FocalPixels, 900, 1100); // the simulated camera has 1000
        Assert.Equal(["tree"], ws.InstallationIds()); // the stops file is not an installation
        Assert.Equal(8, ws.LoadStops("tree")!.Stops.Count);

        // Later: the saved stops are there again, one more is solved together with them.
        var later = Wizard(ws);
        later.Demo = true;
        Assert.Equal(8, later.Stops.Count);
        Assert.All(later.Coverage!, Assert.True);
        Assert.Equal(1.8, later.TreeHeight, 3);
        await later.AddStopCommand.ExecuteAsync(null);
        Assert.Equal(9, later.Stops.Count);
        Assert.True(later.HasResult, later.Status);
        await later.SaveCommand.ExecuteAsync(null);
        Assert.Equal(9, ws.LoadInstallation("tree").Calibration!.StopCount);
        Assert.Equal(9, ws.LoadStops("tree")!.Stops.Count);

        await later.RemoveLastStopCommand.ExecuteAsync(null);
        Assert.Equal(8, later.Stops.Count);
        Assert.True(later.HasResult);
        Assert.True(later.Unsaved);
        later.StartOverCommand.Execute(null);
        Assert.Equal(8, later.Stops.Count); // asked first
        await later.ConfirmCommand.ExecuteAsync(null);
        Assert.Empty(later.Stops);
        Assert.False(later.HasResult);

        ws.DeleteInstallation("tree");
        Assert.Null(ws.LoadStops("tree"));
    }

    [Fact]
    public async Task A_wall_stop_through_the_device_session_places_every_led_and_leaves_the_lights_off()
    {
        const int leds = 40;
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("wall", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Cabinet", leds, ColorFormat.Rgb)]));
        var device = new VirtualDevice("dev", leds);
        var codes = CodeBook.Create(leds);
        var vm = Wizard(ws, new FakeCameraSource(device, FakeCameraSource.WallFrames(leds, codes), codes), new DeviceSession((_, _) => device));
        vm.ModeIndex = 1;
        vm.WallWidth = 0.7;
        Assert.Empty(device.SentFrames); // nothing lights up before a stop is captured

        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.True(device.IsOff);
        Assert.Equal("Identified: 40 of 40 LEDs.", vm.DecodedText);
        await vm.AddStopCommand.ExecuteAsync(null); // again: replaces the stop
        Assert.Single(vm.Stops);
        await vm.SaveCommand.ExecuteAsync(null);

        var saved = ws.LoadInstallation("wall");
        Assert.Equal(ScanMode.Wall2D, saved.Mode);
        Assert.Null(saved.Calibration);
        Assert.All(saved.Leds, l => Assert.Equal(LedStatus.Measured, l.Status));
        Assert.Equal(0.7f, saved.Leds.Max(l => l.Position.X) - saved.Leds.Min(l => l.Position.X), 3);
        Assert.True(saved.Leds[39].Position.Y > saved.Leds[0].Position.Y); // the top row is up
        Assert.Equal(leds, vm.Positions!.Count);
    }

    [Fact]
    public async Task A_demo_wall_with_more_leds_than_one_device_holds_is_all_measured()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("wall", TwoStrings());
        var vm = Wizard(ws);
        (vm.Demo, vm.ModeIndex) = (true, 1);

        await vm.AddStopCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.All(ws.LoadInstallation("wall").Leds, l => Assert.Equal(LedStatus.Measured, l.Status));
    }

    [Theory, InlineData(1, "1 unsaved view", "is"), InlineData(0, "0 unsaved views", "are"), InlineData(3, "3 unsaved views", "are")]
    public void Unsaved_views_are_counted_in_the_singular_and_the_plural(int n, string text, string verb)
    {
        Assert.Equal((text, verb), (ScanViewModel.UnsavedViews(n), ScanViewModel.Are(n)));
        Assert.Equal(n == 1 ? "1 view" : $"{n} views", ScanViewModel.Views(n));
    }

    [Fact]
    public void The_rescan_warning_stays_within_120_characters_with_any_number_of_manual_leds()
    {
        var ws = Workspace.Open(_root);
        var inst = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "x", "Lower", 99999, ColorFormat.Rgb)]);
        foreach (var led in inst.Leds) led.Status = LedStatus.Manual;
        ws.SaveInstallation("corrected", inst);
        var vm = Wizard(ws);
        vm.Selected = vm.Installations.Single(i => i.Id == "corrected");
        Assert.Equal("99999 LEDs were placed by hand. Saving a scan computes all positions again: those are lost.", vm.RescanWarning);
        Assert.True(vm.RescanWarning!.Length <= 120 && !vm.RescanWarning.Contains('\n'));
    }

    [Fact]
    public void An_installation_with_hand_placed_leds_warns_that_a_scan_replaces_them()
    {
        var ws = Workspace.Open(_root);
        var inst = TwoStrings();
        ws.SaveInstallation("plain", inst);
        inst.Leds[3].Status = inst.Leds[4].Status = LedStatus.Manual;
        ws.SaveInstallation("corrected", inst);

        var vm = Wizard(ws);
        vm.Selected = vm.Installations.Single(i => i.Id == "corrected");
        Assert.Contains("2 LEDs were placed by hand", vm.RescanWarning);
        vm.Selected = vm.Installations.Single(i => i.Id == "plain");
        Assert.Null(vm.RescanWarning);
    }

    [Theory]
    [InlineData(0, 0, "not used")]                        // tree: the stop is refused
    [InlineData(1, 1, "camera moved during the capture")] // wall: taken, with a warning
    public async Task A_stop_during_which_the_camera_moved_is_refused_for_a_tree_and_only_warned_about_for_a_wall(int mode, int stops, string says)
    {
        const int leds = 40;
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("i", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Cabinet", leds, ColorFormat.Rgb)]));
        var device = new VirtualDevice("dev", leds);
        var codes = CodeBook.Create(leds);
        var vm = new ScanViewModel(ws, new AppSettings(), new FakeCameraSource(device, FakeCameraSource.WallFrames(leds, codes, shakePx: 3), codes),
            new DeviceSession((_, _) => device), post: a => a()) { HoldMs = 0, SettleTime = TimeSpan.Zero, RetakeDriftPixels = 0.01f };
        vm.ModeIndex = mode;

        await vm.AddStopCommand.ExecuteAsync(null);

        Assert.Contains(says, vm.Status);
        Assert.Equal(stops, vm.Stops.Count);
        Assert.True(device.IsOff);
    }

    private const int Few = 40;
    private readonly VirtualDevice _device = new("dev", Few);

    /// <summary>A wizard on the real path (device session, camera) for the one-device installation "i".</summary>
    private ScanViewModel Real(Workspace ws, bool tree, AppSettings? settings = null)
    {
        if (!ws.InstallationIds().Contains("i"))
            ws.SaveInstallation("i", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Cabinet", Few, ColorFormat.Rgb)]));
        var codes = CodeBook.Create(Few);
        var frames = tree ? FakeCameraSource.TreeFrames(Few, codes, 0) : FakeCameraSource.WallFrames(Few, codes);
        var vm = Wizard(ws, new FakeCameraSource(_device, frames, codes), new DeviceSession((_, _) => _device), settings);
        vm.Selected = vm.Installations.Single(i => i.Id == "i");
        if (!tree) vm.ModeIndex = 1;
        return vm;
    }

    [Fact]
    public async Task A_result_is_saved_for_the_size_it_was_solved_with_and_a_changed_size_must_be_solved_again()
    {
        var ws = Workspace.Open(_root);
        var vm = Real(ws, tree: false);
        vm.WallWidth = 0.7;
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.TreeHeight = 3; // not this mode's size: the result stands
        Assert.True(vm.HasResult);
        vm.WallWidth = 1.4;
        Assert.False(vm.HasResult);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Contains("compute the positions again", vm.Status);

        await vm.SolveCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);
        var saved = ws.LoadInstallation("i");
        Assert.Equal(1.4f, saved.Leds.Max(l => l.Position.X) - saved.Leds.Min(l => l.Position.X), 3);
        Assert.Equal(1.4f, ws.LoadStops("i")!.Size);
    }

    [Fact]
    public async Task Unsaved_stops_keep_their_installation_when_another_one_is_picked_on_another_screen_until_a_yes()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("other", TwoStrings());
        var settings = new AppSettings();
        var vm = Real(ws, tree: true, settings);
        var shell = new ViewModels.ShellViewModel([new ViewModels.PageViewModel("Elsewhere"), vm], new StartupInfo(), settings: settings);
        async Task Go(string title)
        {
            shell.NavigateCommand.Execute(title);
            for (int i = 0; i < 1000 && shell.IsLeaving; i++) await Task.Delay(5, TestContext.Current.CancellationToken);
            Assert.False(shell.IsLeaving);
        }
        await Go(vm.Title);
        Assert.Equal("i", settings.LastInstallationId);
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.True(vm.Unsaved, vm.Status);

        await Go("Elsewhere");
        settings.LastInstallationId = "other"; // picked in the top bar of another screen
        await Go(vm.Title);

        // The scan stays with its stops and asks; the top bar shows what the screen really has, and so do the other screens.
        Assert.Equal("i", shell.InstallationPage!.Selected!.Id);
        Assert.Single(vm.Stops);
        Assert.Contains("Leave this installation?", vm.ConfirmText);
        Assert.Equal("i", settings.LastInstallationId);

        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal("other", vm.Selected!.Id);
        Assert.Empty(vm.Stops);
        Assert.Equal("other", settings.LastInstallationId);
    }

    [Fact]
    public async Task Unsaved_stops_are_kept_in_a_draft_restored_on_reopening_and_only_thrown_away_after_a_yes()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("other", TwoStrings());
        var vm = Real(ws, tree: true);
        vm.TreeHeight = 1.5;
        Assert.False(vm.Unsaved);
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.True(vm.Unsaved);
        Assert.Single(ws.LoadStops("i", draft: true)!.Stops);
        Assert.Equal(["i", "other"], ws.InstallationIds()); // the draft is not an installation

        // Everything that would lose the stop asks first and changes nothing until the answer.
        vm.ModeIndex = 1;
        Assert.Equal((0, 1), (vm.ModeIndex, vm.Stops.Count));
        Assert.NotNull(vm.ConfirmText);
        vm.DismissCommand.Execute(null);
        vm.StartOverCommand.Execute(null);
        Assert.NotNull(vm.ConfirmText);
        vm.DismissCommand.Execute(null);
        await vm.RemoveLastStopCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ConfirmText);
        vm.DismissCommand.Execute(null);
        Assert.Single(vm.Stops);

        vm.Selected = vm.Installations.Single(i => i.Id == "other");
        Assert.Equal("i", vm.Selected!.Id);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal("other", vm.Selected!.Id);
        Assert.Empty(vm.Stops);
        vm.Selected = vm.Installations.Single(i => i.Id == "i"); // back: the draft is offered again
        Assert.Single(vm.Stops);

        var reopened = Real(ws, tree: true);
        Assert.Single(reopened.Stops);
        Assert.True(reopened.Unsaved);
        Assert.Equal(1.5, reopened.TreeHeight, 3);
        Assert.StartsWith("Restored 1 view,", reopened.Status);

        reopened.StartOverCommand.Execute(null);
        await reopened.ConfirmCommand.ExecuteAsync(null);
        Assert.Empty(reopened.Stops);
        Assert.False(reopened.Unsaved);
        Assert.Null(ws.LoadStops("i", draft: true));
    }

    [Fact]
    public async Task While_a_capture_runs_installation_mode_demo_and_the_stop_commands_are_locked()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("a", TwoStrings());
        ws.SaveInstallation("b", TwoStrings());
        var vm = new ScanViewModel(ws, new AppSettings(), new StuckCamera(opens: false), NoDevices, post: a => a());
        Assert.True(vm.StartOverCommand.CanExecute(null));

        var capture = vm.AddStopCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);
        vm.ModeIndex = 1;
        vm.Demo = true;
        vm.Selected = vm.Installations[1];
        Assert.Equal((0, false, "a"), (vm.ModeIndex, vm.Demo, vm.Selected!.Id));
        Assert.Contains("Wait until the capture is done", vm.Status);
        Assert.All(new System.Windows.Input.ICommand[] { vm.SaveCommand, vm.SolveCommand, vm.RemoveLastStopCommand, vm.StartOverCommand, vm.ConfirmCommand },
            c => Assert.False(c.CanExecute(null)));

        vm.CancelCommand.Execute(null);
        await capture.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(vm.IsBusy);
        vm.ModeIndex = 1;
        Assert.Equal(1, vm.ModeIndex);
    }

    [Fact]
    public async Task Demo_stops_are_never_mixed_with_real_ones_and_a_demo_result_asks_before_replacing_a_real_scan()
    {
        var ws = Workspace.Open(_root);
        var vm = Real(ws, tree: false);
        await vm.AddStopCommand.ExecuteAsync(null);
        await vm.SaveCommand.ExecuteAsync(null);
        int sent = _device.SentFrames.Count;

        vm.Demo = true;
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.Equal(sent, _device.SentFrames.Count); // the real lights stay out of it
        Assert.Null(ws.LoadStops("i", draft: true));  // demo stops are not worth a draft
        vm.Demo = false;
        Assert.True(vm.Demo);                         // asked: the demo stop is unsaved
        vm.DismissCommand.Execute(null);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("real scan", vm.ConfirmText);
        Assert.False(ws.LoadStops("i")!.Demo);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.True(ws.LoadStops("i")!.Demo);
        Assert.False(vm.Unsaved);

        vm.Demo = false; // nothing unsaved: switches at once and starts from the beginning
        Assert.False(vm.Demo);
        Assert.Empty(vm.Stops);
    }

    [Fact]
    public async Task Stops_captured_before_the_devices_changed_are_dropped_and_never_saved()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("tree", TwoStrings());
        var vm = Wizard(ws);
        vm.Demo = true;
        await vm.AddStopCommand.ExecuteAsync(null);
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.True(vm.HasResult, vm.Status);

        // On the Installations screen the lower string is swapped for a shorter one; then back to the scan.
        var changed = Installation.CreateUnscanned(
            [new DeviceInfo("c", "virtual", "z", "New", 50, ColorFormat.Rgb), new DeviceInfo("b", "virtual", "y", "Upper", 70, ColorFormat.Rgb)]);
        ws.SaveInstallation("tree", changed);
        vm.Entered();
        Assert.Empty(vm.Stops);
        Assert.False(vm.HasResult);
        Assert.False(vm.Unsaved);
        Assert.Contains("devices changed", vm.Status);

        await vm.AddStopCommand.ExecuteAsync(null);
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Stops.Count);
        await vm.SaveCommand.ExecuteAsync(null);
        var stops = ws.LoadStops("tree")!;
        Assert.Equal(ScanSolver.Chain(changed), stops.Chain);
        Assert.Equal(2, stops.Stops.Count);
        Assert.All(stops.Stops, s => Assert.All(s.ById.Keys, id => Assert.InRange(id, 0, 119)));

        // Also without coming in through Entered: each command checks before it uses the stops.
        ws.SaveInstallation("tree", TwoStrings());
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Empty(vm.Stops);
        Assert.Equal(ScanSolver.Chain(changed), ws.LoadStops("tree")!.Chain); // nothing was written
        ws.SaveInstallation("tree", changed);
        await vm.AddStopCommand.ExecuteAsync(null); // nothing in memory to drop: the capture goes on
        Assert.Single(vm.Stops);
        ws.SaveInstallation("tree", TwoStrings());
        await vm.AddStopCommand.ExecuteAsync(null);
        Assert.Empty(vm.Stops);
        Assert.Contains("devices changed", vm.Status);
    }

    [Fact]
    public void Saved_stops_of_a_newer_version_or_other_devices_are_dropped_with_a_notice()
    {
        var ws = Workspace.Open(_root);
        var inst = TwoStrings();
        foreach (var led in inst.Leds) (led.Status, led.Confidence) = (LedStatus.Measured, 0.8f);
        ws.SaveInstallation("tree", inst);
        var stop = new StopObservations(640, 480, new Dictionary<int, Observation> { [0] = new(new(1, 2), 1) }, 0);
        ws.SaveStops("tree", new SavedStops(ScanSolver.Chain(inst), [stop], [10]));
        Assert.Single(Wizard(ws).Stops);

        ws.SaveStops("tree", new SavedStops(ScanSolver.Chain(inst), [stop], [10]) { Version = SavedStops.CurrentVersion + 1 });
        var newer = Wizard(ws);
        Assert.Empty(newer.Stops);
        Assert.Contains("do not fit", newer.Status);

        ws.SaveStops("tree", new SavedStops(["a:90"], [stop], [10]));
        Assert.Contains("do not fit", Wizard(ws).Status);
    }

    /// <summary>A webcam that opens and then never delivers, or never even opens.</summary>
    internal sealed class StuckCamera(bool opens, Task? stop = null) : ICameraSource
    {
        public IReadOnlyList<string> ListCameras() => ["Stuck"];
        public Task StartAsync(int cameraIndex, CancellationToken ct = default) => opens ? Task.CompletedTask : new TaskCompletionSource().Task;
        public Task StopAsync() => stop ?? Task.CompletedTask;
        public bool IsRunning => false;
        public (int Min, int Max)? ExposureRange => null;
        public bool SetExposure(int? value) => false;
        public bool LockExposureAndWhiteBalance() => false;
        public int Orientation => 0;
        public Task<GrayImage> NextFrameAsync(CancellationToken ct = default) => new TaskCompletionSource<GrayImage>().Task;
        public event Action<GrayImage>? FrameArrived { add { } remove { } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_camera_that_delivers_nothing_ends_the_capture_with_a_message_and_lights_nothing(bool opens)
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("wall", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Cabinet", 40, ColorFormat.Rgb)]));
        var device = new VirtualDevice("dev", 40);
        var vm = new ScanViewModel(ws, new AppSettings(), new StuckCamera(opens), new DeviceSession((_, _) => device), post: a => a())
            { CameraStartTimeout = TimeSpan.FromMilliseconds(100) };

        await vm.AddStopCommand.ExecuteAsync(null);

        Assert.Contains("not delivering frames", vm.Status);
        Assert.Empty(device.SentFrames);
    }

    [Fact]
    public async Task Cancel_ends_a_camera_start_that_hangs()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("wall", TwoStrings());
        var vm = new ScanViewModel(ws, new AppSettings(), new StuckCamera(opens: false), NoDevices, post: a => a());

        var start = vm.StartCameraCommand.ExecuteAsync(null);
        var capture = vm.AddStopCommand.ExecuteAsync(null);
        vm.CancelCommand.Execute(null);
        await Task.WhenAll(start, capture).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.StartsWith("Cancelled", vm.Status);
    }

    private (ScanViewModel Vm, FakeCameraSource Camera) RealWall()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("wall", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Cabinet", 40, ColorFormat.Rgb)]));
        var device = new VirtualDevice("dev", 40);
        var codes = CodeBook.Create(40);
        var camera = new FakeCameraSource(device, FakeCameraSource.WallFrames(40, codes), codes);
        var vm = Wizard(ws, camera, new DeviceSession((_, _) => device));
        vm.ModeIndex = 1;
        return (vm, camera);
    }

    [Theory]
    [InlineData(false)] // the capture starts the camera itself
    [InlineData(true)]  // it was started to aim
    public async Task The_camera_goes_off_when_the_one_view_of_a_wall_is_taken(bool started)
    {
        var (vm, camera) = RealWall();
        if (started)
        {
            await vm.StartCameraCommand.ExecuteAsync(null);
            Assert.True(camera.IsRunning && vm.CameraOn);
        }

        await vm.AddStopCommand.ExecuteAsync(null);

        Assert.True(vm.HasResult, vm.Status);
        Assert.False(camera.IsRunning);
        Assert.False(vm.CameraOn);
        Assert.Null(vm.Preview); // no picture that looks live
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Between_the_views_of_a_tree_the_camera_stays_on_only_if_it_was_started_to_aim(bool started)
    {
        var (vm, camera) = RealWall();
        vm.ModeIndex = 0;
        if (started) await vm.StartCameraCommand.ExecuteAsync(null);

        await vm.AddStopCommand.ExecuteAsync(null);

        Assert.Single(vm.Stops);
        Assert.Equal(started, camera.IsRunning);
        Assert.Equal(started, vm.CameraOn);
    }

    [Fact]
    public async Task Stop_camera_switches_it_off()
    {
        var (vm, camera) = RealWall();
        await vm.StartCameraCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Preview);

        await vm.StopCameraCommand.ExecuteAsync(null);

        Assert.False(camera.IsRunning);
        Assert.False(vm.CameraOn);
        Assert.Null(vm.Preview);
    }

    /// <summary>Opens, but its first picture fails or never comes; counts how often it is stopped.</summary>
    private sealed class NoFirstPicture(Exception? error) : ICameraSource
    {
        public int Stops;
        public IReadOnlyList<string> ListCameras() => ["Camera"];
        public Task StartAsync(int cameraIndex, CancellationToken ct = default) { IsRunning = true; return Task.CompletedTask; }
        public Task StopAsync() { Stops++; IsRunning = false; return Task.CompletedTask; }
        public bool IsRunning { get; private set; }
        public (int Min, int Max)? ExposureRange => null;
        public bool SetExposure(int? value) => false;
        public bool LockExposureAndWhiteBalance() => false;
        public int Orientation => 0;
        public Task<GrayImage> NextFrameAsync(CancellationToken ct = default) =>
            error != null ? Task.FromException<GrayImage>(error) : new TaskCompletionSource<GrayImage>().Task.WaitAsync(ct);
        public event Action<GrayImage>? FrameArrived { add { } remove { } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_camera_start_that_fails_or_is_cancelled_leaves_the_camera_off(bool cancelled)
    {
        var camera = new NoFirstPicture(cancelled ? null : new IOException("unplugged"));
        using var cts = new CancellationTokenSource();
        var start = GapFillService.StartCameraAsync(camera, [], 0, TimeSpan.FromSeconds(30), cts.Token); // as "Find camera"
        if (cancelled) cts.Cancel();

        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        else await Assert.ThrowsAsync<IOException>(() => start);

        Assert.False(camera.IsRunning);
        Assert.Equal(1, camera.Stops);
    }
}
