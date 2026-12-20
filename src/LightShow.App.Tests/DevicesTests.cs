using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

public sealed class DevicesTests : IDisposable
{
    private const int Leds = 100;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-dev-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _ws;
    private readonly FakeTimeProvider _time = new();
    /// <summary>The fake network: which device answers at which address.</summary>
    private readonly Dictionary<string, ILightDevice> _net = [];
    private readonly List<DiscoveredDevice> _found = [];
    private readonly DeviceSession _session;
    private readonly VirtualDevice _tree = new("aa", Leds);

    public DevicesTests()
    {
        _ws = Workspace.Open(_root);
        _session = new DeviceSession(Create, _time);
        _net["10.0.0.1"] = _tree;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private ILightDevice Create(string driver, string address) =>
        _net.TryGetValue(address, out var d) ? d : new FlakyDevice(new VirtualDevice("nobody", 1)) { FailConnects = int.MaxValue };

    private DevicesViewModel Vm() => new(_ws, _session, new ListDiscovery(_found), _time);

    private void Register(DeviceInfo info)
    {
        var r = _ws.LoadRegistry();
        r.AddOrUpdate(info);
        _ws.SaveRegistry(r);
    }

    private static readonly DeviceInfo Tree = new("aa", "virtual", "10.0.0.1", "Tree", Leds, ColorFormat.Rgb);

    private static async Task Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for: " + what);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Runs the whole test, answering "correct" up to the scripted rate of each level. Returns the answers per level.</summary>
    private static async Task<int[]> Answer(FrameRateTestViewModel test, params int[] maxGood)
    {
        var answers = new int[test.Levels.Count];
        await test.StartCommand.ExecuteAsync(null);
        while (test.Current is { } level)
        {
            int i = test.Levels.ToList().IndexOf(level);
            answers[i]++;
            await (test.Fps <= maxGood[i] ? test.LooksCorrectCommand : test.LooksWrongCommand).ExecuteAsync(null);
        }
        return answers;
    }

    // ---- DeviceSession

    [Fact]
    public async Task Session_hands_out_one_object_per_device_and_refuses_a_different_device_at_the_address()
    {
        var first = await _session.ConnectAsync("virtual", "10.0.0.1", ct: Ct);
        Assert.Same(_tree, first);
        Assert.Same(first, await _session.ConnectAsync("virtual", "10.0.0.1", "aa", ct: Ct));
        Assert.Same(first, _session.Find("aa"));

        _net["10.0.0.2"] = new VirtualDevice("zz", 5);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _session.ConnectAsync("virtual", "10.0.0.2", "bb", ct: Ct));
        Assert.Null(_session.Find("zz"));
        Assert.Equal(["aa"], _session.Connected.Keys);
    }

    [Fact]
    public async Task Reconnect_retries_with_growing_waits_and_keeps_the_object()
    {
        var flaky = new FlakyDevice(new VirtualDevice("ff", 5));
        _net["10.0.0.9"] = flaky;
        await _session.ConnectAsync("virtual", "10.0.0.9", ct: Ct);
        flaky.FailConnects = 2;

        var reconnect = _session.ReconnectAsync("ff", ct: Ct);
        var start = _time.GetUtcNow();
        while (!reconnect.IsCompleted)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        await reconnect;

        Assert.Equal(4, flaky.Connects); // the first connect, two failures, one success
        Assert.True(_time.GetUtcNow() - start >= TimeSpan.FromMilliseconds(1500), "waits 0.5 s, then 1 s");
        Assert.Same(flaky, _session.Find("ff"));

        flaky.FailConnects = int.MaxValue;
        var failing = _session.ReconnectAsync("ff", attempts: 1, Ct);
        await Assert.ThrowsAsync<IOException>(() => failing);
    }

    // ---- Devices screen

    [Fact]
    public async Task Discovery_adds_a_new_device_and_moves_a_known_one_keeping_its_name_and_settings()
    {
        var timing = new FrameCostModel(10, 0.2, 30, 0);
        Register(Tree with { Address = "10.0.0.77", Name = "My tree", Timing = timing, Output = OutputMode.FramesOnly });
        _net["10.0.0.2"] = new VirtualDevice("bb", 20, ColorFormat.Aww);
        _found.AddRange([new("virtual", "10.0.0.1", "Twinkly_AA"), new("virtual", "10.0.0.2", "Twinkly_BB"), new("virtual", "10.0.0.3", "Ghost")]);
        var vm = Vm();

        await vm.DiscoverCommand.ExecuteAsync(null);

        var saved = _ws.LoadRegistry().Devices;
        Assert.Equal(
            [Tree with { Name = "My tree", Timing = timing, Output = OutputMode.FramesOnly }, new DeviceInfo("bb", "virtual", "10.0.0.2", "bb", 20, ColorFormat.Aww)],
            saved);
        Assert.Equal(saved, vm.Items.Select(i => i.Info));
        Assert.All(vm.Items, i => Assert.Equal("Connected", i.Status));
        Assert.Equal("3 found, 1 new.", vm.Status);
        Assert.Contains("Ghost at 10.0.0.3", vm.Notice); // the one that did not answer is named, the others still count
        Assert.Empty(_tree.SentFrames); // finding devices lights nothing
        Assert.Empty(_tree.SolidColors);
    }

    [Fact]
    public async Task Add_by_address_rename_output_mode_and_remove_are_saved()
    {
        var vm = Vm();
        vm.NewAddress = "not an address!";
        await vm.AddCommand.ExecuteAsync(null);
        vm.NewAddress = "10.0.0.50"; // nobody there
        await vm.AddCommand.ExecuteAsync(null);
        Assert.Empty(vm.Items);
        Assert.Contains("10.0.0.50", vm.Notice);

        vm.NewAddress = " 10.0.0.1 ";
        await vm.AddCommand.ExecuteAsync(null);
        var item = Assert.Single(vm.Items);
        Assert.Same(item, vm.Selected);
        Assert.Null(vm.Notice);

        item.Name = "  Tree ";
        item.Name = " ";
        item.FramesOnly = true;
        Assert.Equal(Tree with { Driver = "twinkly", Output = OutputMode.FramesOnly }, Assert.Single(_ws.LoadRegistry().Devices));
        Assert.Equal("Tree", item.Name);

        item.Address = "10.0.0.8";
        Assert.Equal("10.0.0.8", _ws.LoadRegistry().Find("aa")!.Address);
        Assert.Null(_session.Find("aa")); // the old connection is closed

        await item.RemoveCommand.ExecuteAsync(null);
        Assert.Empty(vm.Items);
        Assert.Empty(_ws.LoadRegistry().Devices);
    }

    [Fact]
    public async Task Connect_shows_the_status_and_an_unreachable_device_does_not_throw()
    {
        Register(Tree);
        Register(new DeviceInfo("cc", "virtual", "10.0.0.60", "Gone", 5, ColorFormat.Rgb));
        var vm = Vm();
        Assert.All(vm.Items, i => Assert.Equal("Not connected", i.Status));

        await vm.Items[0].ConnectCommand.ExecuteAsync(null);
        await vm.Items[1].ConnectCommand.ExecuteAsync(null);

        Assert.Equal("Connected", vm.Items[0].Status);
        Assert.StartsWith("Not reachable", vm.Items[1].Status);
        Assert.False(vm.Items[1].IsBusy);
    }

    [Fact]
    public async Task Identify_blinks_the_device_and_leaves_it_off()
    {
        Register(Tree);
        var vm = Vm();

        var identify = vm.Items[0].IdentifyCommand.ExecuteAsync(null);
        while (!identify.IsCompleted)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        await identify;

        Assert.Equal(6, _tree.SentFrames.Count);
        Assert.All(_tree.SentFrames[0], c => Assert.Equal(Rgb.White, c));
        Assert.All(_tree.SentFrames[1], c => Assert.Equal(Rgb.Black, c));
        Assert.True(_tree.IsOff);
    }

    [Fact]
    public void A_damaged_device_list_is_reported_and_kept_aside()
    {
        File.WriteAllText(_ws.DevicesPath, "{ nope");
        var vm = Vm();
        Assert.Empty(vm.Items);
        Assert.Contains("devices.json.bad", vm.Notice);
        Assert.Equal("{ nope", File.ReadAllText(_ws.DevicesPath + ".bad"));
    }

    // ---- Frame-rate test

    [Theory]
    [InlineData(47, 30, 18, 9, 55)]
    [InlineData(60, 1, 2, 59, 31)]
    public async Task Binary_search_finds_the_scripted_rate_of_every_level_and_the_fit_is_saved(params int[] maxGood)
    {
        Register(Tree);
        var vm = Vm();
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        var test = vm.Test!;
        Assert.Equal(5, test.Levels.Count);
        Assert.Empty(_tree.SentFrames); // opening the test lights nothing

        var answers = await Answer(test, maxGood);

        Assert.Equal(maxGood, test.Levels.Select(l => l.MaxGoodFps!.Value));
        Assert.All(answers, n => Assert.InRange(n, 1, 6));
        var expected = FrameCostModel.Fit([(5, maxGood[0]), (25, maxGood[1]), (50, maxGood[2]), (100, maxGood[3])], maxGood[4]);
        Assert.Equal(expected, test.Model);
        Assert.Equal(expected, _ws.LoadRegistry().Find("aa")!.Timing);
        Assert.Equal(expected, vm.Items[0].Info.Timing);
        Assert.NotEmpty(_tree.SolidColors); // the last level went over the solid-color path
        Assert.False(test.IsRunning);
        Assert.True(_tree.IsOff);
    }

    [Fact]
    public async Task Skipped_and_hopeless_levels_keep_the_earlier_values_and_frames_only_has_no_solid_level()
    {
        var old = new FrameCostModel(11, 0.3, 40, 7);
        Register(Tree with { Timing = old });
        var vm = Vm();
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        var test = vm.Test!;

        await test.StartCommand.ExecuteAsync(null);
        while (test.Current!.Fraction != null) await test.LooksWrongCommand.ExecuteAsync(null); // wrong even at 1 fps
        await test.SkipLevelCommand.ExecuteAsync(null);
        Assert.Contains("Nothing was measured", test.Notice);
        Assert.Equal(old, _ws.LoadRegistry().Find("aa")!.Timing);

        await Answer(test, 0, 0, 0, 0, 20); // only the solid level
        Assert.Equal(old with { SolidColorMs = 50 }, _ws.LoadRegistry().Find("aa")!.Timing);

        await vm.CloseTestCommand.ExecuteAsync(null);
        vm.Items[0].FramesOnly = true;
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Test!.Levels.Count);
    }

    [Fact]
    public async Task Frames_go_out_at_the_asked_rate()
    {
        var test = new FrameRateTestViewModel(_tree, Tree, _ => { }, _time);
        await test.StartCommand.ExecuteAsync(null);
        Assert.Equal(30, test.Fps);
        var period = TimeSpan.FromSeconds(1.0 / 30);

        await Until(() => _tree.SentFrames.Count == 1, "the first frame");
        for (int n = 2; n <= 6; n++)
        {
            await Task.Delay(30, TestContext.Current.CancellationToken);
            Assert.Equal(n - 1, _tree.SentFrames.Count); // nothing goes out before its time
            _time.Advance(period);
            await Until(() => _tree.SentFrames.Count == n, $"frame {n}");
        }

        // Exactly 5 % of the LEDs change from frame to frame.
        Assert.Equal(5, _tree.SentFrames[1].Zip(_tree.SentFrames[2]).Count(p => p.First != p.Second));
        await test.StopAsync();
    }

    [Fact]
    public async Task Leaving_the_screen_stops_the_output_and_switches_the_device_off()
    {
        Register(Tree);
        var shell = App.ConfigureServices(_ws, new AppSettings())
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton<DeviceFactory>(Create)
            .AddSingleton<IDeviceDiscovery>(new ListDiscovery(_found))
            .BuildServiceProvider().GetRequiredService<ShellViewModel>();
        var vm = Assert.IsType<DevicesViewModel>(shell.CurrentPage);

        // Opened but never started: closing must not touch the device.
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        shell.NavigateCommand.Execute("Settings");
        await Until(() => vm.Test == null, "the test to close");
        Assert.False(_tree.IsOff);

        shell.NavigateCommand.Execute("Devices");
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        var test = vm.Test!;
        await test.StartCommand.ExecuteAsync(null);
        await Until(() => _tree.SentFrames.Count == 1, "the first frame");

        shell.NavigateCommand.Execute("Settings");
        await Until(() => vm.Test == null, "the test to close");

        Assert.True(_tree.IsOff);
        Assert.False(test.IsRunning);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Single(_tree.SentFrames); // nothing after the stop, not even a keep-alive
        Assert.True(_tree.IsOff);
        Assert.Null(_ws.LoadRegistry().Find("aa")!.Timing); // an unfinished test saves nothing
    }

    [AvaloniaFact]
    public void The_devices_screen_renders_in_the_shell()
    {
        Register(Tree with { Timing = new FrameCostModel(10, 0.2, 30, 0) });
        var shell = App.CreateShell(_ws, new AppSettings());
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = new MainView { DataContext = shell } };
        window.Show();
        var vm = (DevicesViewModel)shell.CurrentPage;
        vm.Selected = vm.Items[0];
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var view = Assert.Single(window.GetVisualDescendants().OfType<DevicesView>());
        Assert.Contains(view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(), t => t.Text == vm.Items[0].TimingText);
    }

    private sealed class ListDiscovery(List<DiscoveredDevice> found) : IDeviceDiscovery
    {
        public async IAsyncEnumerable<DiscoveredDevice> DiscoverAsync(TimeSpan timeout, [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var d in found)
            {
                await Task.Yield();
                yield return d;
            }
        }
    }

    /// <summary>A device whose next <see cref="FailConnects"/> connects fail.</summary>
    private sealed class FlakyDevice(VirtualDevice inner) : ILightDevice
    {
        public int FailConnects, Connects;
        public string Id => inner.Id;
        public string Name => inner.Name;
        public int PixelCount => inner.PixelCount;
        public ColorFormat ColorFormat => inner.ColorFormat;
        public DeviceCapabilities Capabilities => inner.Capabilities;

        public Task ConnectAsync(CancellationToken ct = default)
        {
            Connects++;
            return FailConnects-- > 0 ? Task.FromException(new IOException("no answer")) : Task.CompletedTask;
        }

        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => inner.SendFrameAsync(frame, ct);
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
        public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
        public Task SetOffAsync(CancellationToken ct = default) => inner.SetOffAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
