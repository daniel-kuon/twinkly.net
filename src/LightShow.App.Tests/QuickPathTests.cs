using System.Numerics;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Simulation;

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

    /// <summary>A camera looking at a flat 8 x 5 grid of LEDs: every frame shows what the virtual device was sent last.</summary>
    private sealed class FakeCamera(VirtualDevice device) : ICameraSource
    {
        private readonly CodeBook _codes = CodeBook.Create(Leds);
        private readonly StopCapture _frames = SyntheticFrames.Render(
            new SyntheticTree(
                [.. Enumerable.Range(0, Leds).Select(i => new Vector3(i % 8 * 0.1f - 0.35f, i / 8 * 0.1f + 0.8f, 0))],
                [.. Enumerable.Repeat(Vector3.UnitZ, Leds)]),
            SimCamera.LookAt(new Vector3(0, 1, 2), new Vector3(0, 1, 0), 600, 640, 480), CodeBook.Create(Leds), 0, 0, seed: 1);

        public bool IsRunning { get; private set; }
        public (int Min, int Max)? ExposureRange => null;
        public bool SetExposure(int? value) => false;
        public event Action<GrayImage>? FrameArrived;
        public IReadOnlyList<string> ListCameras() => ["Fake"];
        public Task StartAsync(int cameraIndex, CancellationToken ct = default) { IsRunning = true; return Task.CompletedTask; }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }

        public Task<GrayImage> NextFrameAsync(CancellationToken ct = default)
        {
            var lit = device.SentFrames[^1].Select(c => c.R > 0).ToArray();
            var image = lit.All(on => on) ? _frames.AllOnStart
                : !lit.Any(on => on) ? _frames.AllOff
                : _frames.PatternFrames[Enumerable.Range(0, _codes.Bits).Single(bit => _codes.PatternFrame(bit).SequenceEqual(lit))];
            FrameArrived?.Invoke(image);
            return Task.FromResult(image);
        }
    }

    [Fact]
    public async Task Adding_a_device_and_scanning_saves_a_placed_wall_installation_and_leaves_the_lights_off()
    {
        var ws = Workspace.Open(_root);
        var device = new VirtualDevice("dev", Leds);
        var vm = new ScanViewModel(ws, new AppSettings(), new FakeCamera(device), new VirtualAccess(device), a => a()) { HoldMs = 0, WallWidth = 0.7, SettleTime = TimeSpan.Zero };

        await vm.AddDeviceCommand.ExecuteAsync(null);
        Assert.Empty(device.SentFrames); // adding a device lights nothing
        await vm.ScanCommand.ExecuteAsync(null);

        Assert.StartsWith("Scan saved: 40 of 40", vm.Status);
        Assert.True(device.IsOff);
        var saved = ws.LoadInstallation(vm.Selected!.Id);
        Assert.Equal(ScanMode.Wall2D, saved.Mode);
        Assert.All(saved.Leds, l => Assert.Equal(LedStatus.Measured, l.Status));
        Assert.Equal(0.7f, saved.Leds.Max(l => l.Position.X) - saved.Leds.Min(l => l.Position.X), 3);
        Assert.True(saved.Leds[39].Position.Y > saved.Leds[0].Position.Y); // the top row is up
        Assert.Equal(Leds, vm.Positions!.Count);
        Assert.NotNull(vm.Preview);
    }

    [Fact]
    public async Task A_scan_that_fails_reports_it_and_switches_the_lights_off()
    {
        var ws = Workspace.Open(_root);
        var device = new VirtualDevice("dev", Leds);
        var vm = new ScanViewModel(ws, new AppSettings(), camera: null, new VirtualAccess(device), a => a());
        await vm.AddDeviceCommand.ExecuteAsync(null);

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Contains("no camera", vm.Status);
        Assert.Empty(device.SentFrames);
    }

    [Fact]
    public async Task Play_sends_frames_to_the_device_and_stop_switches_it_off()
    {
        var ws = Workspace.Open(_root);
        var device = new VirtualDevice("dev", Leds);
        var access = new VirtualAccess(device);
        ws.SaveInstallation("a", Installation.CreateUnscanned([await access.ProbeAsync("x", TestContext.Current.CancellationToken)]));
        var vm = new EffectTestViewModel(ws, new AppSettings(), new OutputEngine(new DeviceSession((_, _) => device), post: a => a())) { Fps = 60 };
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
        var shell = App.CreateShell(ws, new AppSettings());
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = new Views.MainView { DataContext = shell } };
        window.Show();

        shell.NavigateCommand.Execute("Scan");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ScanView>());

        shell.NavigateCommand.Execute("Effects");
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var view = Assert.Single(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<EffectTestView>());
        Assert.NotEmpty(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).OfType<Avalonia.Controls.Slider>());
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Closing_the_window_while_playing_switches_the_lights_off()
    {
        var ws = Workspace.Open(_root);
        var device = new VirtualDevice("dev", Leds);
        var access = new VirtualAccess(device);
        ws.SaveInstallation("a", Installation.CreateUnscanned([await access.ProbeAsync("x", TestContext.Current.CancellationToken)]));
        var effects = new EffectTestViewModel(ws, new AppSettings(), new OutputEngine(new DeviceSession((_, _) => device)));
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
