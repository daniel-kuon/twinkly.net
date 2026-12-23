using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using LightShow.Scanning;
using Microsoft.Extensions.DependencyInjection;

[assembly: AvaloniaTestApplication(typeof(LightShow.App.Tests.TestAppBuilder))]

namespace LightShow.App.Tests;

public static class TestAppBuilder
{
    /// <summary>Set to 1 to draw real pixels (Skia), for the screenshot helpers. Off by default: the tests measure
    /// with the headless platform's own font, and real fonts would move what they click.</summary>
    public const string RenderVariable = "LIGHTSHOW_RENDER";
    public static bool Renders => Environment.GetEnvironmentVariable(RenderVariable) == "1";

    /// <summary>Where a screenshot helper saves: <c>&lt;repo&gt;/.superpowers/sdd/&lt;round&gt;/&lt;file&gt;</c>. The folder is created, so a
    /// helper never fails on a clean checkout. With no file it is the folder itself.</summary>
    public static string ShotPath(string round, string file = "", [CallerFilePath] string here = "")
    {
        string folder = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", ".superpowers", "sdd", round));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, file);
    }

    public static AppBuilder BuildAvaloniaApp() => Renders
        ? AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        : AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class ShellViewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-view-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private (Window, ListBox) Show(double width)
    {
        var window = new Window
        {
            Width = width, Height = 700,
            Content = new MainView { DataContext = TestShell.Create(Workspace.Open(_root), new AppSettings()) },
        };
        window.Show();
        return (window, window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Nav"));
    }

    [AvaloniaFact]
    public void Wide_window_has_side_navigation()
    {
        var (_, nav) = Show(1200);
        Assert.Equal(Dock.Left, DockPanel.GetDock(nav));
        Assert.Equal(8, nav.ItemCount);
        Assert.Equal(Orientation.Vertical, nav.GetVisualDescendants().OfType<StackPanel>().First().Orientation);
        Assert.Equal(["Setup", "Output"], GroupHeaders(nav).Where(t => t.IsEffectivelyVisible).Select(t => t.Text));
    }

    [AvaloniaFact]
    public void Narrow_window_has_bottom_tabs()
    {
        var (_, nav) = Show(400);
        Assert.Equal(Dock.Bottom, DockPanel.GetDock(nav));
        Assert.Equal(Orientation.Horizontal, nav.GetVisualDescendants().OfType<StackPanel>().First().Orientation);
        Assert.Equal(8, GroupHeaders(nav).Count);
        Assert.DoesNotContain(GroupHeaders(nav), t => t.IsEffectivelyVisible); // tabs have no room for them
    }

    [AvaloniaFact]
    public void Selecting_a_tab_shows_that_screen()
    {
        var (window, nav) = Show(1200);
        var shell = (ShellViewModel)((MainView)window.Content!).DataContext!;
        nav.SelectedIndex = 7;
        Dispatcher.UIThread.RunJobs();
        Assert.IsType<SettingsViewModel>(shell.CurrentPage);
        Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());
        nav.SelectedIndex = 6;
        Dispatcher.UIThread.RunJobs();
        Assert.IsType<BackupPageViewModel>(shell.CurrentPage);
        Assert.Single(window.GetVisualDescendants().OfType<BackupView>());
    }

    /// <summary>The app's shell over fakes: installation "a" is a scanned wall of 120 LEDs (every 6th not seen), its
    /// lights answer every address, a camera sees them and the search finds them. Placing by camera does not wait.</summary>
    private (ShellViewModel Shell, FakeCameraSource Camera) Rigged()
    {
        var rig = GapRig.Wall();
        rig.Inst.Name = "Living room wall";
        var workspace = Workspace.Open(_root);
        workspace.SaveInstallation("a", rig.Inst);
        var camera = rig.Camera();
        var shell = App.ConfigureServices(workspace, new AppSettings { LastInstallationId = "a" }).WithOwnClock(workspace)
            .AddSingleton<ICameraSource>(camera)
            .AddSingleton<IDeviceDiscovery>(new ListDiscovery([new DiscoveredDevice("virtual", "10.0.0.7", "Wall lights")]))
            .AddSingleton<DeviceFactory>((_, _) => rig.Lights)
            .BuildServiceProvider().GetRequiredService<ShellViewModel>();
        var gapFill = shell.Pages.OfType<ScanPageViewModel>().Single().Correction.GapFill;
        (gapFill.Hold, gapFill.Warmup) = (TimeSpan.Zero, TimeSpan.Zero);
        return (shell, camera);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Waited in vain for " + what);
            await Task.Delay(2, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Where a control is in the window.</summary>
    private static Rect Box(Window window, Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
    private static Rect Box(Window window, Visual root, string name) => Box(window, root.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name));

    private static async Task OpenScan(ShellViewModel shell, ScanStep step)
    {
        var page = shell.Pages.OfType<ScanPageViewModel>().Single();
        shell.NavigateCommand.Execute("Scan");
        await Until(() => shell.CanInteract && !page.IsSwitching, "the Scan screen");
        page.IsAdvanced = true;
        await Until(() => !page.IsSwitching, "the advanced steps");
        page.Step = step;
        await Until(() => !page.IsSwitching, "the step to change");
    }

    /// <summary>The Fix step places by camera: the camera's place is found and its picture shows.</summary>
    private static async Task PlaceByCamera(ShellViewModel shell, FakeCameraSource camera)
    {
        await OpenScan(shell, ScanStep.Correct);
        var correction = shell.Pages.OfType<ScanPageViewModel>().Single().Correction;
        correction.SelectedIndex = 3; // not seen by the scan
        await correction.LocateCameraCommand.ExecuteAsync(null);
        Assert.True(correction.IsPlacing, correction.Status);
        await camera.NextFrameAsync(TestContext.Current.CancellationToken);
        await Until(() => correction.CameraImage != null, "the camera picture");
    }

    private static async Task OpenWizard(ShellViewModel shell)
    {
        var wizard = shell.Pages.OfType<SetupWizardViewModel>().Single();
        if (shell.CurrentPage != wizard) shell.NavigateCommand.Execute(wizard.Title);
        await Until(() => shell.CurrentPage == wizard && shell.CanInteract && !wizard.Devices.DiscoverCommand.IsRunning && wizard.Lights.Count == 1, "the wizard's search");
    }

    [AvaloniaFact]
    public async Task On_a_phone_the_scan_steps_stack_in_one_column()
    {
        var (shell, camera) = Rigged();
        var window = new Window { Width = 390, Height = 844, Content = new MainView { DataContext = shell } };
        window.Show();

        await OpenScan(shell, ScanStep.Scan);
        var scan = window.GetVisualDescendants().OfType<ScanView>().Single();
        Rect side = Box(window, scan, "Side"), pictures = Box(window, scan, "Pictures");
        Assert.True(side.Bottom <= pictures.Top + 0.5, $"{side} {pictures}");
        Assert.True(pictures.Width > 300 && pictures.Height >= 400, pictures.ToString());
        // One scroller for the page: the side column is at its full height, Capture is reached by scrolling the page.
        var page = scan.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "StepScroller");
        var sideScroller = scan.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "Side");
        Assert.True(sideScroller.Extent.Height <= sideScroller.Viewport.Height + 0.5, $"{sideScroller.Extent} {sideScroller.Viewport}");
        Assert.True(page.Extent.Height > page.Viewport.Height, $"{page.Extent} {page.Viewport}");
        var capture = scan.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CaptureButton");
        double captureAt = capture.TranslatePoint(default, (Visual)page.Content!)!.Value.Y;
        Assert.True(captureAt >= 0 && captureAt + capture.Bounds.Height <= page.Extent.Height, $"{captureAt} {page.Extent}");

        await PlaceByCamera(shell, camera);
        var fix = window.GetVisualDescendants().OfType<CorrectionView>().Single();
        Rect fixSide = Box(window, fix, "Side"), placing = Box(window, fix, "Placing"),
            view = Box(window, fix.GetVisualDescendants().OfType<PointCloudView>().Single());
        Assert.True(fixSide.Bottom <= placing.Top + 0.5 && placing.Bottom <= view.Top + 0.5 && view.Height >= 200, $"{fixSide} {placing} {view}");
        Assert.True(placing.Width > 300, placing.ToString());

        await OpenWizard(shell);
        var test = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == "Test colors");
        Assert.True(Box(window, test).Right <= 390, Box(window, test).ToString());

        // The tabs at the bottom scroll sideways: the last one can be reached.
        var nav = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Nav");
        var tabs = nav.GetVisualDescendants().OfType<ScrollViewer>().First();
        Assert.True(tabs.Extent.Width > tabs.Viewport.Width, $"{tabs.Extent} {tabs.Viewport}");
        tabs.Offset = new Vector(tabs.Extent.Width - tabs.Viewport.Width, 0);
        Dispatcher.UIThread.RunJobs();
        var last = nav.GetVisualDescendants().OfType<ListBoxItem>().Last();
        Assert.True(Box(window, last).Right <= 390.5, Box(window, last).ToString());
        await shell.ShutdownAsync();
        window.Close();
    }

    /// <summary>Not a test: draws the screens of the app review into its folder, to look at.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshot_of_the_app_review_screens</c>.</summary>
    [AvaloniaTheory, InlineData("show-1100"), InlineData("show-860"), InlineData("scan-step1"), InlineData("properties"),
     InlineData("phone-scan"), InlineData("phone-correct"), InlineData("phone-wizard")]
    public async Task Screenshot_of_the_app_review_screens(string name)
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshots.");
        string png = TestAppBuilder.ShotPath("2026-12-22-app-review", name + ".png");
        SectionMemory.Forget();
        var (shell, camera) = Rigged();
        var (width, height) = name switch { "show-1100" => (1100, 760), "show-860" => (860, 760), _ when name.StartsWith("phone") => (390, 844), _ => (1400, 900) };
        var window = new Window { Width = width, Height = height, Content = new MainView { DataContext = shell } };
        window.Show();
        switch (name)
        {
            case "scan-step1" or "phone-scan":
                await OpenScan(shell, ScanStep.Scan);
                break;
            case "phone-correct":
                await PlaceByCamera(shell, camera);
                break;
            case "phone-wizard":
                await OpenWizard(shell);
                break;
            default: // the Show screen with a few clips, the last one selected
                var show = shell.Pages.OfType<ShowViewModel>().Single();
                shell.NavigateCommand.Execute("Show");
                await Until(() => shell.CanInteract && !show.IsSwitching, "the Show screen");
                var timeline = show.Timeline;
                foreach (var (effect, start, length, track) in ((string, double, double, int)[])[("fire", 0, 9, 0), ("chase", 0, 4, 1), ("sparkle", 5, 4, 2), ("sphere", 2, 5, 1)])
                {
                    while (timeline.Tracks.Count <= track) timeline.AddTrackCommand.Execute(null);
                    timeline.SelectTrack(track);
                    timeline.SelectedEffect = timeline.Effects.First(e => e.TypeName == effect);
                    timeline.SeekCommand.Execute(start);
                    timeline.AddClipCommand.Execute(null);
                    timeline.SelectedClip!.Duration = length;
                }
                break;
        }
        Save(png);
        if (name is "phone-scan" or "phone-correct") // the step scrolls as one page: its end too
        {
            var page = window.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "StepScroller" && v.IsEffectivelyVisible);
            page.Offset = new Vector(0, page.Extent.Height - page.Viewport.Height);
            Save(png.Replace(".png", "-end.png"));
        }
        await shell.ShutdownAsync();
        window.Close();

        void Save(string file)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using (var frame = window.CaptureRenderedFrame())
            {
                Assert.NotNull(frame);
#pragma warning disable CS0618 // the plain PNG save is all this needs
                frame.Save(file);
#pragma warning restore CS0618
            }
            Assert.True(new FileInfo(file).Length > 10_000, "The picture is empty: " + file);
        }
    }

    [AvaloniaFact]
    public void A_wrapped_segmented_row_keeps_the_arrow_keys()
    {
        var list = new ListBox { Classes = { "segmented" }, ItemsSource = new[] { "1 Lights", "2 Installation", "3 Speed", "4 Scan", "5 Fix", "6 Check", "7 Done" } };
        var window = new Window { Width = 150, Height = 300, Content = list };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var items = list.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        int lastOfRow = items.FindLastIndex(i => i.Bounds.Y == items[0].Bounds.Y);
        Assert.InRange(lastOfRow, 0, items.Count - 2); // the row goes on in a second line

        list.SelectedIndex = lastOfRow;
        Assert.True(items[lastOfRow].Focus());
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(lastOfRow + 1, list.SelectedIndex);
        Assert.True(items[lastOfRow + 1].Bounds.Y > items[0].Bounds.Y);
        window.Close();
    }

    private static List<TextBlock> GroupHeaders(ListBox nav) => [.. nav.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("navgroup"))];

    private static string Here([CallerFilePath] string path = "") => path;

    /// <summary>Not a test: draws the shell on the Bake, Backup and Settings screens into the plan's folder, to look at.
    /// Run with <c>LIGHTSHOW_RENDER=1 dotnet test --filter Screenshots_of_the_navigation</c>.</summary>
    [AvaloniaFact]
    public async Task Screenshots_of_the_navigation_bake_backup_and_settings()
    {
        if (!TestAppBuilder.Renders) Assert.Skip($"Set {TestAppBuilder.RenderVariable}=1 to draw the screenshots.");
        string folder = TestAppBuilder.ShotPath("2026-12-22-ui-restructure");
        var workspace = Workspace.Open(_root);
        workspace.SaveInstallation("tree", new LightShow.Core.Installation { Name = "Christmas tree" });
        workspace.SaveShow("Xmas", new LightShow.Effects.Show());
        var shell = TestShell.Create(workspace, new AppSettings());
        var window = new Window { Width = 1100, Height = 760, Content = new MainView { DataContext = shell } };
        window.Show();
        foreach (var (title, file) in ((string, string)[])[("Bake", "nav-bake.png"), ("Backup", "backup.png"), ("Settings", "settings.png"), ("Devices", "devices.png"), ("Installations", "installations.png")])
        {
            shell.NavigateCommand.Execute(title);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
#pragma warning disable CS0618 // the plain PNG save is all this needs
            frame.Save(Path.Combine(folder, file));
#pragma warning restore CS0618
        }
        await shell.ShutdownAsync();
        window.Close();
    }

    private sealed class BrokenPage() : PageViewModel("Broken"), IInstallationPage
    {
        public System.Collections.ObjectModel.ObservableCollection<InstallationChoice> Installations { get; } = [new("a", "A"), new("b", "B")];
        public InstallationChoice? Selected { get; set => SetProperty(ref field, value); }
        public override void Entered() => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void A_screen_that_fails_to_open_says_so_and_the_top_bar_still_follows()
    {
        var settings = new AppSettings();
        var page = new BrokenPage();

        var shell = new ShellViewModel([page], new StartupInfo(), settings: settings);

        Assert.Equal("'Broken' could not be opened: boom", shell.Notice);
        page.Selected = page.Installations[1];
        Assert.Equal("b", settings.LastInstallationId);
    }

    private sealed class HangingPage(string title) : PageViewModel(title)
    {
        public override Task LeaveAsync() => new TaskCompletionSource().Task; // never stops
    }

    [Fact]
    public async Task Warnings_stay_within_120_characters_with_long_names()
    {
        string title = new('T', 60);
        var shell = new ShellViewModel([new HangingPage(title), new HangingPage("Next")], new StartupInfo()) { LeaveWait = TimeSpan.FromMilliseconds(30) };
        shell.CurrentPage = shell.Pages[1];
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (shell.Notice == null && waited.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(5, TestContext.Current.CancellationToken);
        Assert.NotNull(shell.Notice);
        Assert.True(shell.Notice!.Length <= 120 && !shell.Notice.Contains('\n'), shell.Notice);
        Assert.EndsWith("' is slow to stop. Wait before using the lights here.", shell.Notice);
    }
}
