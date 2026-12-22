using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.VisualTree;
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
            Content = new MainView { DataContext = App.CreateShell(Workspace.Open(_root), new AppSettings()) },
        };
        window.Show();
        return (window, window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Nav"));
    }

    [AvaloniaFact]
    public void Wide_window_has_side_navigation()
    {
        var (_, nav) = Show(1200);
        Assert.Equal(Dock.Left, DockPanel.GetDock(nav));
        Assert.Equal(7, nav.ItemCount);
        Assert.Equal(Orientation.Vertical, nav.GetVisualDescendants().OfType<StackPanel>().First().Orientation);
    }

    [AvaloniaFact]
    public void Narrow_window_has_bottom_tabs()
    {
        var (_, nav) = Show(400);
        Assert.Equal(Dock.Bottom, DockPanel.GetDock(nav));
        Assert.Equal(Orientation.Horizontal, nav.GetVisualDescendants().OfType<StackPanel>().First().Orientation);
    }

    [AvaloniaFact]
    public void Selecting_a_tab_shows_that_screen()
    {
        var (window, nav) = Show(1200);
        nav.SelectedIndex = 6;
        Assert.IsType<SettingsViewModel>(((ShellViewModel)((MainView)window.Content!).DataContext!).CurrentPage);
    }
}
