using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;

namespace LightShow.App.Tests;

public sealed class QuickPathTests : IDisposable
{
    private const int Leds = 40;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-quick-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private sealed class VirtualAccess(VirtualDevice device) : DeviceAccess
    {
        public override ILightDevice Open(DeviceInfo d) => device;
        public override Task<DeviceInfo> ProbeAsync(string address, CancellationToken ct = default) =>
            Task.FromResult(new DeviceInfo(device.Id, "virtual", address, "Cabinet", device.PixelCount, ColorFormat.Rgb));
    }

    [Fact]
    public async Task Play_sends_frames_to_the_device_and_stop_switches_it_off()
    {
        var ws = Workspace.Open(_root);
        var device = new VirtualDevice("dev", Leds);
        var access = new VirtualAccess(device);
        ws.SaveInstallation("a", Installation.CreateUnscanned([await access.ProbeAsync("x", TestContext.Current.CancellationToken)]));
        var vm = new EffectTestViewModel(ws, new AppSettings(), new OutputEngine(new DeviceSession((_, _) => device), post: a => a()), post: a => a(), document: new ShowDocument(ws, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), a => a())) { Fps = 60 };
        Assert.NotEmpty(vm.Params);
        Assert.Empty(device.SentFrames);

        await vm.PlayCommand.ExecuteAsync(null);
        Assert.True(vm.IsPlaying, vm.Status);
        vm.Params[0].Value = vm.Params[0].Max; // while playing
        vm.SelectedEffect = vm.Effects.First(e => e.TypeName == "sparkle");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await vm.StopCommand.ExecuteAsync(null);

        Assert.False(vm.IsPlaying);
        Assert.True(device.SentFrames.Count + device.SolidColors.Count > 2, vm.Status);
        Assert.Contains(device.SentFrames, f => f.Any(c => c != Rgb.Black));
        Assert.True(device.IsOff);
        Assert.Equal(Leds, vm.Colors!.Count);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void The_scan_and_effects_screens_render_in_the_shell()
    {
        var ws = Workspace.Open(_root);
        ws.SaveInstallation("a", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "x", "Cabinet", Leds, ColorFormat.Rgb)]));
        var shell = TestShell.Create(ws, new AppSettings());
        var window = new Avalonia.Controls.Window { Width = 1400, Height = 700, Content = new Views.MainView { DataContext = shell } }; // wide: the Show screen has its side panels open
        window.Show();

        shell.NavigateCommand.Execute("Scan");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ScanView>());

        shell.NavigateCommand.Execute("Show");
        shell.ShowPage!.EditedScene = shell.ShowPage.Effects.Scenes[0];
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var view = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ShowView>());
        Assert.NotEmpty(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).OfType<Avalonia.Controls.Slider>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Closing_the_window_while_playing_switches_the_lights_off()
    {
        var ws = Workspace.Open(_root);
        var device = new VirtualDevice("dev", Leds);
        var access = new VirtualAccess(device);
        ws.SaveInstallation("a", Installation.CreateUnscanned([await access.ProbeAsync("x", TestContext.Current.CancellationToken)]));
        var effects = new EffectTestViewModel(ws, new AppSettings(), new OutputEngine(new DeviceSession((_, _) => device), post: a => a()), post: a => a(), document: new ShowDocument(ws, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), a => a()));
        var shell = new ViewModels.ShellViewModel([effects], new StartupInfo());
        var window = new Views.MainWindow { DataContext = shell };
        window.Show();
        await effects.PlayCommand.ExecuteAsync(null);
        Assert.True(effects.IsPlaying, effects.Status);

        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        for (int i = 0; i < 100 && !closed; i++) await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.True(closed);
        Assert.True(device.IsOff);
        Assert.False(effects.IsPlaying);
    }
}
