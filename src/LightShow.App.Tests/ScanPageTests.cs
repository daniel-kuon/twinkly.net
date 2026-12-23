using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using LightShow.Effects;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

/// <summary>The Scan screen: the scan wizard and the correction as steps of one page.</summary>
public sealed class ScanPageTests : IDisposable
{
    private const int Leds = 8;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-scanpage-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly AppSettings _settings = new();
    private readonly Workspace _ws;
    private readonly OutputEngine _engine;

    public ScanPageTests()
    {
        _ws = Workspace.Open(_root);
        _ws.SaveInstallation("a", Scanned("A", Leds));
        _ws.SaveInstallation("b", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Other", Leds, ColorFormat.Rgb)]));
        _engine = new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a());
    }

    /// <summary>The corners of a box; LED 3 was not seen well, LED 5 not at all.</summary>
    private static Installation Scanned(string name, int leds)
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", leds, ColorFormat.Rgb)]);
        inst.Name = name;
        for (int i = 0; i < leds; i++)
            (inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence) = (new Vector3(i % 2 * 2, i / 2 % 2 * 4, i / 4), LedStatus.Measured, 0.9f);
        (inst.Leds[3].Status, inst.Leds[3].Confidence) = (LedStatus.Uncertain, 0.4f);
        (inst.Leds[5].Status, inst.Leds[5].Confidence) = (LedStatus.Interpolated, 0.3f);
        return inst;
    }

    public void Dispose()
    {
        _engine.StopAsync().Wait();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private ScanPageViewModel Page(ICameraSource? camera = null, TimeSpan? leaveWait = null)
    {
        var session = new DeviceSession((_, _) => _device, _time);
        return new ScanPageViewModel(new ScanViewModel(_ws, _settings, camera, session, _engine, a => a()) { HoldMs = 0, SettleTime = TimeSpan.Zero },
            new CorrectionViewModel(_ws, _settings, _engine, session, camera, a => a())) { LeaveWait = leaveWait ?? TimeSpan.FromSeconds(5), IsAdvanced = true };
    }

    private async Task Until(Func<bool> condition, string what = "the step to change")
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Waited in vain for " + what);
            _time.Advance(TimeSpan.FromSeconds(0.1));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }

    private bool Lit => !_device.IsOff && _device.SentFrames.Count > 0 && _device.SentFrames[^1].Any(c => c != Rgb.Black);

    [Fact]
    public void Scan_screen_steps_are_scan_fix_check()
    {
        string Label(ScanStep s) => (string)ScanPageViewModel.StepLabel.Convert(s, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)!;
        Assert.Equal(["1 Scan", "2 Fix", "3 Check"], new[] { ScanStep.Scan, ScanStep.Correct, ScanStep.Check }.Select(Label));
    }

    [AvaloniaFact]
    public async Task The_steps_share_one_installation_and_correct_shows_the_saved_scan()
    {
        var page = Page();
        page.Entered();
        Assert.Same(page.Scan.Installations, page.Installations);
        List<string?> raised = [];
        page.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        _settings.LastInstallationId = "a"; // as the top bar writes it
        page.Step = ScanStep.Correct;
        await Until(() => !page.IsSwitching);
        Assert.Equal("a", page.Correction.Selected!.Id);
        Assert.Same(page.Correction.Installations, page.Installations);
        Assert.Same(page.Correction.Selected, page.Selected);
        Assert.Equal(_ws.LoadInstallation("a").Leds.Count, page.Correction.Positions!.Count);
        Assert.Contains(nameof(page.Installations), raised); // the top bar's picker takes the other list
        Assert.Contains(nameof(page.Selected), raised);

        // Picked in the top bar: the step that shows takes it; nothing picked (the list is read again) changes nothing.
        page.Selected = page.Installations.Single(i => i.Id == "b");
        Assert.Equal("b", page.Correction.Selected!.Id);
        page.Selected = null;
        Assert.Equal("b", page.Correction.Selected!.Id);
        _settings.LastInstallationId = "b"; // as the shell does on that
        page.Step = ScanStep.Scan;
        await Until(() => !page.IsSwitching);
        Assert.Equal("b", page.Scan.Selected!.Id);
        Assert.Same(page.Scan.Selected, page.Selected);
    }

    [AvaloniaFact]
    public async Task Going_to_scan_ends_the_correction_lights_and_leaving_check_ends_the_slice()
    {
        var page = Page();
        _settings.LastInstallationId = "a";
        page.Step = ScanStep.Correct; // not showing yet: only recorded
        Assert.False(page.IsSwitching);
        page.Entered();
        page.Correction.SelectedIndex = 4;
        page.Correction.OnLights = true;
        await Until(() => Lit, "the selected LED to blink");

        page.Step = ScanStep.Scan;
        await Until(() => !page.IsSwitching);
        Assert.True(_device.IsOff);
        Assert.False(page.Correction.OnLights);
        Assert.False(_engine.IsRunning);

        page.Step = ScanStep.Check;
        await Until(() => !page.IsSwitching);
        Assert.True(page.Correction.IsCheckStep);
        page.Correction.Slice.IsOn = true;
        page.Step = ScanStep.Correct;
        Assert.False(page.IsSwitching); // the same view model: nothing is left
        Assert.False(page.Correction.IsCheckStep);
        Assert.False(page.Correction.Slice.IsOn);
    }

    [AvaloniaFact]
    public async Task A_capture_is_cancelled_when_the_step_changes()
    {
        var page = Page(new ScanWizardTests.StuckCamera(opens: false));
        _settings.LastInstallationId = "a";
        page.Entered();
        var capture = page.Scan.AddStopCommand.ExecuteAsync(null);
        Assert.True(page.Scan.IsBusy);

        page.Step = ScanStep.Correct;
        await Until(() => !page.IsSwitching);
        Assert.True(capture.IsCompleted);
        Assert.False(page.Scan.IsBusy);
        Assert.False(Lit);
        Assert.Equal("a", page.Correction.Selected!.Id);

        // Leaving the screen stops both steps; coming back shows the step it was on.
        await page.LeaveAsync();
        page.Step = ScanStep.Check;
        Assert.False(page.IsSwitching);
        page.Entered();
        Assert.True(page.Correction.IsCheckStep);
    }

    private (Window Window, ScanPageViewModel Page) Show()
    {
        var page = Page();
        _settings.LastInstallationId = "a";
        var window = new Window { Width = 1300, Height = 800, Content = new ScanPageView { DataContext = page } };
        window.Show();
        page.Entered();
        Dispatcher.UIThread.RunJobs();
        return (window, page);
    }

    private static int FillGapsButtons(Window window) =>
        window.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && b.Content as string == "Fill gaps");

    [AvaloniaFact]
    public void Fill_gaps_is_offered_once()
    {
        var (window, page) = Show();
        Assert.Equal(0, FillGapsButtons(window));
        page.Step = ScanStep.Correct;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, FillGapsButtons(window));
        page.Step = ScanStep.Check;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, FillGapsButtons(window));
    }

    [AvaloniaFact]
    public void One_point_cloud_shows_at_a_time()
    {
        var (window, page) = Show();
        foreach (var step in page.Steps)
        {
            page.Step = step;
            Dispatcher.UIThread.RunJobs();
            Assert.Single(window.GetVisualDescendants().OfType<PointCloudView>(), c => c.IsEffectivelyVisible);
            Assert.Equal(step == ScanStep.Scan, window.GetVisualDescendants().OfType<ScanView>().Single().IsEffectivelyVisible);
            Assert.Equal(step != ScanStep.Scan, window.GetVisualDescendants().OfType<CorrectionView>().Single().IsEffectivelyVisible);
        }
    }

    [AvaloniaFact]
    public void The_steps_are_a_row_of_three_and_each_shows_its_sections()
    {
        var (window, page) = Show();
        var steps = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Steps");
        Assert.Equal(["1 Scan", "2 Fix", "3 Check"], page.Steps.Select(s => ScanPageViewModel.StepLabel.Convert(s, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Contains("segmented", steps.Classes);
        steps.SelectedItem = ScanStep.Check;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ScanStep.Check, page.Step);

        bool Shown(string heading) => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == heading);
        Assert.True(Shown("Slice check") && Shown("Automatic check") && Shown("Selected LED"));
        Assert.False(Shown("LEDs") || Shown("LEDs the scan did not see"));
        page.Step = ScanStep.Correct;
        Dispatcher.UIThread.RunJobs();
        Assert.True(Shown("LEDs") && Shown("Selected LED") && Shown("LEDs the scan did not see"));
        Assert.False(Shown("Slice check") || Shown("Automatic check"));
        // No page titles and no paragraphs: the explanations are behind "?".
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text is "Scan" or "Correct" && t.FontSize >= 20);
        Assert.True(window.GetVisualDescendants().OfType<Help>().Count(h => h.IsEffectivelyVisible) >= 4);

        page.Step = ScanStep.Scan;
        Dispatcher.UIThread.RunJobs();
        var warning = window.GetVisualDescendants().OfType<Border>().Single(b => b.IsEffectivelyVisible && b.Classes.Contains("warning"));
        Assert.Equal("Capturing flashes the lights in fast patterns.", warning.GetVisualDescendants().OfType<TextBlock>().Single().Text);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Classes.Contains("unit") && t.Text == "m");
        window.GetVisualDescendants().OfType<Expander>().Single(e => e.Name == "MoreSettings").IsExpanded = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Classes.Contains("unit") && t.Text == "ms");
        SectionMemory.Forget();
    }

    [AvaloniaFact]
    public void Scan_step_one_puts_the_camera_before_capture_and_folds_more_settings()
    {
        SectionMemory.Forget();
        var page = Page();
        var window = new Window { Width = 1400, Height = 900, Content = new ScanView { DataContext = page.Scan } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        double Top(string name) => window.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name).TranslatePoint(default, window)!.Value.Y;

        string[] order = ["ModeBox", "CameraBox", "Guidance", "CaptureButton", "ViewsList", "ComputeButton"];
        Assert.Equal(order, order.OrderBy(Top));
        Assert.True(order.Zip(order.Skip(1)).All(p => Top(p.First) < Top(p.Second)));
        var moreSettings = window.GetVisualDescendants().OfType<Expander>().Single(e => e.Name == "MoreSettings");
        Assert.False(moreSettings.IsExpanded);
        Assert.Equal("ScanMore", SectionMemory.GetKey(moreSettings));
        var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "StepScroller");
        Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 0.5); // on a desktop the step fits the window: no page scroll
        window.Close();
    }

    [AvaloniaFact]
    public void The_installations_scan_button_opens_the_scan_step()
    {
        var shell = TestShell.Create(_ws, _settings);
        var page = shell.Pages.OfType<ScanPageViewModel>().Single();
        page.IsAdvanced = true;
        shell.NavigateCommand.Execute("Scan");
        page.Step = ScanStep.Correct;
        shell.NavigateCommand.Execute("Installations");
        var installations = Assert.IsType<InstallationsViewModel>(shell.CurrentPage);
        installations.Selected = installations.Items.Single(i => i.Id == "b");

        installations.OpenScanCommand.Execute(null);

        Assert.Equal("Scan", shell.CurrentPage.Title);
        Assert.Equal(ScanStep.Scan, page.Step);
        Assert.Equal("b", page.Selected!.Id);
    }

    [AvaloniaFact]
    public void The_top_bar_follows_the_step()
    {
        var shell = TestShell.Create(_ws, _settings);
        var window = new Window { Width = 1300, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        var page = shell.Pages.OfType<ScanPageViewModel>().Single();
        var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "InstallationPicker");
        page.IsAdvanced = true;
        shell.NavigateCommand.Execute("Scan");
        Dispatcher.UIThread.RunJobs();
        picker.SelectedItem = page.Scan.Installations.Single(i => i.Id == "b");
        Assert.Equal("b", _settings.LastInstallationId);

        page.Step = ScanStep.Correct;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(page.Correction.Installations, picker.ItemsSource);
        Assert.Equal("b", page.Correction.Selected!.Id);
        Assert.Same(page.Correction.Selected, picker.SelectedItem);
        Assert.Equal("b", page.Scan.Selected!.Id); // the step that was left keeps its own

        picker.SelectedItem = page.Correction.Installations.Single(i => i.Id == "a");
        Assert.Equal("a", _settings.LastInstallationId);
        page.Step = ScanStep.Scan;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("a", page.Scan.Selected!.Id);
        Assert.Same(page.Scan.Selected, picker.SelectedItem);
        Assert.Equal("a", _settings.LastInstallationId);
    }

    // ----- fix round 1 -----

    [AvaloniaFact]
    public async Task While_the_step_that_was_left_is_stopping_the_screen_and_the_picker_cannot_be_used()
    {
        var gate = new TaskCompletionSource();
        var page = Page(new ScanWizardTests.StuckCamera(opens: false, gate.Task));
        var shell = new ShellViewModel([page], new StartupInfo(), _engine, settings: _settings);
        var window = new Window { Width = 1300, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "InstallationPicker");
        var correct = window.GetVisualDescendants().OfType<CorrectionView>().Single();
        var scan = window.GetVisualDescendants().OfType<ScanView>().Single();
        Assert.True(picker.IsEffectivelyEnabled && scan.IsEffectivelyEnabled);

        page.Step = ScanStep.Correct; // the camera takes its time to stop
        Dispatcher.UIThread.RunJobs();
        Assert.True(page.IsSwitching);
        Assert.False(shell.CanPickInstallation);
        Assert.False(picker.IsEffectivelyEnabled);
        Assert.True(correct.IsEffectivelyVisible);
        Assert.False(correct.IsEffectivelyEnabled); // "On the real lights", "Find camera": not before the scan's lights are off
        Assert.False(scan.IsEffectivelyEnabled);

        gate.SetResult();
        await Until(() => !page.IsSwitching);
        Dispatcher.UIThread.RunJobs();
        Assert.True(shell.CanPickInstallation);
        Assert.True(picker.IsEffectivelyEnabled && correct.IsEffectivelyEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_screen_entered_while_its_step_is_changing_does_not_share_what_that_step_had_before()
    {
        var page = Page(new ScanWizardTests.StuckCamera(opens: false, new TaskCompletionSource().Task), TimeSpan.FromMilliseconds(200));
        _settings.LastInstallationId = "a";
        page.Entered();
        page.Step = ScanStep.Correct;
        await Until(() => !page.IsSwitching);
        Assert.Equal("a", page.Correction.Selected!.Id);
        page.Step = ScanStep.Scan;
        await Until(() => !page.IsSwitching);
        _settings.LastInstallationId = "b"; // picked meanwhile
        page.Step = ScanStep.Correct;
        Assert.True(page.IsSwitching);

        var shell = new ShellViewModel([page], new StartupInfo(), _engine, settings: _settings); // enters the screen
        Assert.Equal("b", _settings.LastInstallationId); // Correct still has "a": it has not been entered
        Assert.False(shell.CanPickInstallation);
        await Until(() => !page.IsSwitching);
        Assert.Equal("b", page.Correction.Selected!.Id);
        Assert.Equal("b", _settings.LastInstallationId);
        Assert.True(shell.CanPickInstallation);
    }

    [AvaloniaFact]
    public async Task A_step_that_hangs_while_stopping_does_not_lock_the_screen()
    {
        var page = Page(new ScanWizardTests.StuckCamera(opens: false, new TaskCompletionSource().Task), TimeSpan.FromMilliseconds(50));
        _settings.LastInstallationId = "a";
        page.Entered();
        _settings.LastInstallationId = "b";
        page.Step = ScanStep.Correct;
        Assert.True(page.IsSwitching);
        var sw = Stopwatch.StartNew();
        await Until(() => !page.IsSwitching);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), "The page's own limit ends the wait, not the camera's.");
        Assert.Equal("b", page.Correction.Selected!.Id); // entered all the same
    }

    /// <summary>A camera whose permission question stays open until the gate opens, whatever is cancelled.</summary>
    private sealed class SlowPermission(Task gate) : ICameraSource
    {
        public IReadOnlyList<string> ListCameras() => ["Camera"];
        public Task EnsurePermissionAsync(CancellationToken ct = default) => gate;
        public Task StartAsync(int cameraIndex, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public bool IsRunning => false;
        public (int Min, int Max)? ExposureRange => null;
        public bool SetExposure(int? value) => false;
        public bool LockExposureAndWhiteBalance() => false;
        public int Orientation => 0;
        public Task<LightShow.Scanning.GrayImage> NextFrameAsync(CancellationToken ct = default) => new TaskCompletionSource<LightShow.Scanning.GrayImage>().Task.WaitAsync(ct);
        public event Action<LightShow.Scanning.GrayImage>? FrameArrived { add { } remove { } }
    }

    [AvaloniaFact]
    public async Task Going_to_check_waits_until_placing_by_camera_has_ended()
    {
        var gate = new TaskCompletionSource();
        var page = Page(new SlowPermission(gate.Task));
        _settings.LastInstallationId = "a";
        page.Step = ScanStep.Correct;
        page.Entered();
        page.Correction.SelectedIndex = 3;
        var locate = page.Correction.LocateCameraCommand.ExecuteAsync(null); // "Find camera": still starting the camera
        Assert.False(locate.IsCompleted, page.Correction.Status);

        page.Step = ScanStep.Check;
        Assert.True(page.IsSwitching);
        Assert.True(page.Correction.IsCheckStep);
        gate.SetResult();
        await Until(() => !page.IsSwitching);
        Assert.True(locate.IsCompleted);
        Assert.False(page.Correction.IsPlacing);
        Assert.False(Lit);

        page.Step = ScanStep.Correct;
        await Until(() => !page.IsSwitching);
        Assert.Equal(3, page.Correction.SelectedIndex); // the same part: it is not read again
    }

    [AvaloniaFact]
    public void The_correction_number_boxes_take_a_comma_and_a_point_in_german()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        try
        {
            var (window, page) = Show();
            var vm = page.Correction;
            Assert.Empty(window.GetVisualDescendants().OfType<NumericUpDown>());
            TextBox Box(string name) => window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == name);
            void Type(string name, string text)
            {
                var box = Box(name);
                box.Focus();
                box.Text = text;
                window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
            }

            page.Step = ScanStep.Correct;
            Dispatcher.UIThread.RunJobs();
            Type("StepBox", "0,05");
            Assert.Equal(0.05, vm.Step);
            Type("StepBox", "0.02");
            Assert.Equal(0.02, vm.Step);
            Assert.Equal("0,02", Box("StepBox").Text);
            Type("StepBox", "-3");
            Assert.Equal(0, vm.Step);
            Assert.Equal("0", Box("StepBox").Text);
            vm.ChangeStepCommand.Execute("+");
            vm.ChangeStepCommand.Execute("+");
            Assert.Equal(0.02, vm.Step);
            vm.ChangeStepCommand.Execute("-");
            vm.ChangeStepCommand.Execute("-");
            vm.ChangeStepCommand.Execute("-");
            Assert.Equal(0, vm.Step);

            page.Step = ScanStep.Check;
            Dispatcher.UIThread.RunJobs();
            Type("ThicknessBox", "0,25");
            Assert.Equal(0.25, vm.Slice.Thickness);
            Type("ThicknessBox", "0.5");
            Assert.Equal(0.5, vm.Slice.Thickness);
            Type("ThicknessBox", "-1");
            Assert.Equal(0, vm.Slice.Thickness);
            Type("ThresholdBox", "7,5");
            Assert.Equal(7.5, vm.Verification.ThresholdPixels);
            Type("ThresholdBox", "4.5");
            Assert.Equal(4.5, vm.Verification.ThresholdPixels);
            Type("ThresholdBox", "0");
            Assert.Equal(1, vm.Verification.ThresholdPixels);
            window.Close();
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>Not a test: draws the Scan screen on the Correct step to <c>.superpowers/sdd/2026-12-22-ui-restructure/scan-screen.png</c>.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_scan_screen</c>.</summary>
    [AvaloniaFact]
    public async Task Screenshot_of_the_scan_screen()
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshot.");
        string png = TestAppBuilder.ShotPath("2026-12-22-ui-restructure", "scan-screen.png");

        // A tree scanned in demo mode: 300 LEDs winding up a cone, some uncertain, some not seen.
        const int leds = 300;
        var tree = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", leds, ColorFormat.Rgb)]);
        tree.Name = "Christmas tree";
        for (int i = 0; i < leds; i++)
        {
            float h = i / (float)leds, r = 0.6f * (1 - h), a = i * 0.35f;
            var status = i % 37 == 5 ? LedStatus.Interpolated : i % 23 == 7 ? LedStatus.Uncertain : LedStatus.Measured;
            (tree.Leds[i].Position, tree.Leds[i].Status, tree.Leds[i].Confidence) = (new Vector3(r * MathF.Cos(a), 1.8f * h, r * MathF.Sin(a)), status, status == LedStatus.Measured ? 0.9f : 0.3f);
        }
        _ws.DeleteInstallation("a");
        _ws.DeleteInstallation("b");
        _ws.SaveInstallation("tree", tree);

        var shell = TestShell.Create(_ws, _settings);
        var window = new Window { Width = 1400, Height = 860, Content = new MainView { DataContext = shell } };
        window.Show();
        var page = shell.Pages.OfType<ScanPageViewModel>().Single();
        page.IsAdvanced = true;
        shell.NavigateCommand.Execute("Scan");
        page.Step = ScanStep.Correct;
        await Until(() => !page.IsSwitching);
        page.Correction.SelectedIndex = 30;

        foreach (var (step, file) in ((ScanStep, string)[])[(ScanStep.Correct, png), (ScanStep.Check, png.Replace(".png", "-check.png")), (ScanStep.Scan, png.Replace(".png", "-scan.png"))])
        {
            page.Step = step;
            await Until(() => !page.IsSwitching);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
#pragma warning disable CS0618 // the plain PNG save is all this needs
            frame.Save(file);
#pragma warning restore CS0618
            Assert.True(new FileInfo(file).Length > 10_000, "The picture is empty: " + file);
        }
        await shell.ShutdownAsync();
        window.Close();
    }

    [AvaloniaFact]
    public void A_view_built_on_a_later_step_does_not_pass_through_the_first()
    {
        var page = Page();
        page.Step = ScanStep.Check; // the page is not entered: nothing to stop, the step changes at once
        var steps = new List<ScanStep>();
        page.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ScanPageViewModel.Step)) steps.Add(page.Step); };

        var window = new Window { Width = 1300, Height = 800, Content = new ScanPageView { DataContext = page } };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(steps); // the step bar did not pick its first entry on the way
        Assert.Equal(ScanStep.Check, page.Step);
        var bar = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Steps");
        Assert.Equal(ScanStep.Check, bar.SelectedItem);
        Assert.Equal(SelectionMode.AlwaysSelected, bar.SelectionMode); // and a step always shows
    }

    [AvaloniaFact]
    public void The_capture_is_ended_with_stop_capture_which_shows_only_while_it_runs()
    {
        var (window, page) = Show();
        var stop = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => b.Command == page.Scan.CancelCommand);
        Assert.Equal("Stop capture", stop.Content); // the same words in the wizard
        Assert.False(stop.IsEffectivelyVisible); // nothing runs: no grey button
    }


    [AvaloniaFact]
    public async Task Fixing_and_checking_use_the_camera_the_scan_used()
    {
        var page = Page();
        _settings.LastInstallationId = "a";
        page.Entered();
        page.Scan.Cameras.Add("Laptop");
        page.Scan.Cameras.Add("Webcam");
        page.Scan.CameraIndex = 1;

        page.Step = ScanStep.Correct;
        await Until(() => !page.IsSwitching);

        Assert.Equal(["Laptop", "Webcam"], page.Correction.Verification.Cameras);
        Assert.Equal(1, page.Correction.Verification.CameraIndex);
    }

    [AvaloniaFact]
    public void Persist_now_saves_open_corrections()
    {
        var page = Page();
        _settings.LastInstallationId = "a";
        page.Step = ScanStep.Correct;
        page.Entered();
        page.Correction.SelectedIndex = 3;
        page.Correction.MarkCorrectCommand.Execute(null);
        Assert.NotEqual(LedStatus.Manual, _ws.LoadInstallation("a").Leds[3].Status); // only in memory so far
        var shell = new ShellViewModel([page], new StartupInfo());

        shell.PersistNow(); // Android stops the app, or it crashes

        Assert.Equal(LedStatus.Manual, _ws.LoadInstallation("a").Leds[3].Status);
    }
}
