using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Pages;
using LightShow.App.ViewModels;
using LightShow.App.Views;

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
