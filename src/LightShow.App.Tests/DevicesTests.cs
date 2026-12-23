using System.Diagnostics;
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

    /// <summary>Runs the whole test: at each level moves the slider one above the scripted rate and reports issues
    /// there (60 = still fine at 60, null = skip), then fits and saves.</summary>
    private static async Task Run(FrameRateTestViewModel test, params int?[] maxGood)
    {
        await test.StartCommand.ExecuteAsync(null);
        while (test.Current is { } level)
            await Record(test, maxGood[test.Levels.ToList().IndexOf(level)]);
        await test.FitAndSaveCommand.ExecuteAsync(null);
    }

    private static Task Record(FrameRateTestViewModel test, int? maxGood)
    {
        if (maxGood == null) return test.SkipLevelCommand.ExecuteAsync(null);
        test.Fps = Math.Min(maxGood.Value + 1, FrameRateTestViewModel.MaxFps);
        return (maxGood == FrameRateTestViewModel.MaxFps ? test.StillFineCommand : test.IssuesStartHereCommand).ExecuteAsync(null);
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

    [Fact]
    public async Task A_device_list_that_cannot_be_read_right_now_is_never_overwritten()
    {
        Register(Tree with { Name = "My tree" });
        string before = File.ReadAllText(_ws.DevicesPath);
        DevicesViewModel vm;
        using (new FileStream(_ws.DevicesPath, FileMode.Open, FileAccess.Read, FileShare.None)) // e.g. a sync tool has it open
            vm = Vm();
        Assert.True(vm.IsReadOnly);
        Assert.Empty(vm.Items);

        vm.NewAddress = "10.0.0.1";
        await vm.AddCommand.ExecuteAsync(null);
        _found.Add(new("virtual", "10.0.0.1", "Twinkly_AA"));
        await vm.DiscoverCommand.ExecuteAsync(null);

        Assert.Empty(vm.Items);
        Assert.Contains("Retry", vm.Notice);
        Assert.Equal(before, File.ReadAllText(_ws.DevicesPath));
        Assert.False(File.Exists(_ws.DevicesPath + ".bad"));

        vm.RetryCommand.Execute(null);
        Assert.False(vm.IsReadOnly);
        Assert.Null(vm.Notice);
        Assert.Equal("My tree", Assert.Single(vm.Items).Name);
        vm.Items[0].Name = "Renamed";
        Assert.Equal("Renamed", _ws.LoadRegistry().Find("aa")!.Name);
    }

    [Fact]
    public async Task A_device_connected_earlier_is_logged_in_again_before_it_is_used()
    {
        var flaky = new FlakyDevice(new VirtualDevice("ff", 5));
        _net["10.0.0.9"] = flaky;
        Register(new DeviceInfo("ff", "virtual", "10.0.0.9", "Flaky", 5, ColorFormat.Rgb));
        var vm = Vm();
        var item = vm.Items[0];
        await item.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(1, flaky.Connects);

        // The login ran out meanwhile, and the first new login fails too.
        flaky.FailConnects = 1;
        var open = item.TestCommand.ExecuteAsync(null);
        while (!open.IsCompleted)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, Ct);
        }
        Assert.Equal(3, flaky.Connects);
        Assert.Equal("Connected", item.Status);
        await vm.CloseTestCommand.ExecuteAsync(null); // back to the list; the open test had the lights to itself

        // Gone for good: three tries, then the status says so and nothing is lit.
        flaky.FailConnects = int.MaxValue;
        var identify = item.IdentifyCommand.ExecuteAsync(null);
        while (!identify.IsCompleted)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, Ct);
        }
        Assert.Equal(6, flaky.Connects);
        Assert.StartsWith("Not reachable", item.Status);
        Assert.Empty(flaky.Inner.SentFrames);
    }

    [Fact]
    public async Task Leaving_the_screen_ends_a_running_identify()
    {
        Register(Tree);
        var vm = Vm();
        var identify = vm.Items[0].IdentifyCommand.ExecuteAsync(null);
        await Until(() => _tree.SentFrames.Count == 1, "the first blink");

        await vm.LeaveAsync();
        await identify; // without the clock moving on

        Assert.Single(_tree.SentFrames);
        Assert.True(_tree.IsOff);
        Assert.Equal("Connected", vm.Items[0].Status);
    }

    [Fact]
    public async Task Identify_and_the_open_frame_rate_test_hold_the_hardware_lease_and_leaving_gives_it_back_with_the_device_off()
    {
        Register(Tree);
        _session.HandOverWait = TimeSpan.FromMilliseconds(30);
        var vm = Vm();
        var item = vm.Items[0];

        // Something else has the lights: Identify says so and lights nothing.
        using (await _session.AcquireAsync("Bake", Ct))
        {
            await item.IdentifyCommand.ExecuteAsync(null);
            Assert.Contains("in use by Bake", item.Status);
            Assert.Empty(_tree.SentFrames);
            await item.TestCommand.ExecuteAsync(null);
            Assert.Null(vm.Test);
        }

        var identify = item.IdentifyCommand.ExecuteAsync(null);
        await Until(() => _tree.SentFrames.Count == 1, "the first blink");
        Assert.Equal("Identify", _session.HardwareOwner);
        await vm.LeaveAsync(); // waits for the device to be switched off
        Assert.True(identify.IsCompleted);
        Assert.True(_tree.IsOff);
        Assert.Null(_session.HardwareOwner);

        await item.TestCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Test);
        Assert.Equal("the frame-rate test", _session.HardwareOwner);
        await vm.LeaveAsync();
        Assert.Null(vm.Test);
        Assert.Null(_session.HardwareOwner);
    }

    [Fact]
    public async Task A_frame_rate_test_opened_while_the_screen_is_left_holds_nothing()
    {
        var gate = new TaskCompletionSource();
        var slow = new FlakyDevice(new VirtualDevice("ff", 5)) { ConnectGate = gate.Task };
        _net["10.0.0.9"] = slow;
        Register(new DeviceInfo("ff", "virtual", "10.0.0.9", "Slow", 5, ColorFormat.Rgb));
        var vm = Vm();
        var item = vm.Items[0];

        var open = item.TestCommand.ExecuteAsync(null);
        await Until(() => slow.Connects == 1, "the connect to begin");
        await vm.LeaveAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct); // to another screen while the device is slow to answer
        gate.SetResult();
        await open;

        Assert.Null(vm.Test);
        Assert.Null(_session.HardwareOwner);
        Assert.False(item.IsBusy);
        Assert.DoesNotContain("cancel", item.Status, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Device_calls_wait_while_another_owner_has_the_lights()
    {
        const string busy = "'Bake' is using the lights; try again when it is done.";
        var flaky = new FlakyDevice(new VirtualDevice("ff", 5));
        _net["10.0.0.9"] = flaky;
        _net["10.0.0.2"] = new VirtualDevice("bb", 20);
        _found.Add(new("virtual", "10.0.0.2", "Twinkly_BB"));
        Register(new DeviceInfo("ff", "virtual", "10.0.0.9", "Flaky", 5, ColorFormat.Rgb));
        var vm = Vm();
        var item = vm.Items[0];
        await item.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(1, flaky.Connects);

        using (await _session.AcquireAsync("Bake", Ct)) // e.g. a bake that goes on after its screen was left
        {
            await item.ConnectCommand.ExecuteAsync(null);
            Assert.Equal(1, flaky.Connects);
            Assert.Equal(busy, item.Status);

            await vm.DiscoverCommand.ExecuteAsync(null);
            Assert.Equal(busy, vm.Notice);
            vm.NewAddress = "10.0.0.2";
            await vm.AddCommand.ExecuteAsync(null);
            Assert.Equal(busy, vm.Notice);
            Assert.Same(item, Assert.Single(vm.Items));

            item.Address = "10.0.0.8";
            Assert.Equal("10.0.0.9", item.Address);
            Assert.Equal(busy, item.Status);
            Assert.NotNull(_session.Find("ff")); // still connected: the owner is using it

            await item.RemoveCommand.ExecuteAsync(null);
            Assert.Same(item, Assert.Single(vm.Items));
            Assert.Equal("10.0.0.9", Assert.Single(_ws.LoadRegistry().Devices).Address);
        }

        // The lights are free again: the same calls go through.
        await item.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(2, flaky.Connects);
        Assert.Equal("Connected", item.Status);
        await vm.DiscoverCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Items.Count);
    }

    [Fact]
    public async Task Stopping_the_frame_rate_test_does_not_switch_off_a_device_that_hangs_in_a_send()
    {
        var gate = new TaskCompletionSource();
        var hung = new Troubled(new VirtualDevice("ff", Leds)) { SendGate = gate.Task };
        var test = new FrameRateTestViewModel(hung, Tree, _ => { }, _time);
        await test.StartCommand.ExecuteAsync(null);
        await hung.Hung.WaitAsync(Ct);

        await Advance(test.StopAsync(), TimeSpan.FromSeconds(1)); // gives the send twice DeviceOutput.StopGrace

        Assert.Equal(0, Volatile.Read(ref hung.OffCalls)); // not while it is inside the send
        Assert.Contains("lights may still be on", test.Notice);
        gate.SetResult();
    }

    /// <summary>A device with a solid-color path whose frame sends can be made to never return.</summary>
    private sealed class SolidHanging(VirtualDevice inner) : ILightDevice, ISolidColorOutput
    {
        public volatile Task? SendGate;
        public int Hanging, OffCalls, SolidColors;
        public string Id => inner.Id;
        public string Name => inner.Name;
        public int PixelCount => inner.PixelCount;
        public ColorFormat ColorFormat => inner.ColorFormat;
        public DeviceCapabilities Capabilities => inner.Capabilities;
        public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
        public async Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
        {
            if (SendGate is not { } gate) return;
            Interlocked.Increment(ref Hanging);
            await gate.ConfigureAwait(false);
        }
        public Task SetSolidColorAsync(Rgb color, CancellationToken ct = default)
        {
            Interlocked.Increment(ref SolidColors);
            return Task.CompletedTask;
        }
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
        public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
        public Task SetOffAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref OffCalls);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task The_frame_rate_test_starts_no_new_output_on_a_device_that_hangs_in_a_send()
    {
        var gate = new TaskCompletionSource();
        var hung = new SolidHanging(new VirtualDevice("ff", Leds));
        var test = new FrameRateTestViewModel(hung, Tree, _ => { }, _time);
        Assert.Null(test.Levels[^1].Fraction); // the last level flashes in solid color: it needs an output of its own
        await test.StartCommand.ExecuteAsync(null);
        for (int i = 0; i < test.Levels.Count - 2; i++) await test.SkipLevelCommand.ExecuteAsync(null);
        hung.SendGate = gate.Task; // from here on a frame never returns, whatever its token says
        while (Volatile.Read(ref hung.Hanging) == 0)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(1, Ct);
        }

        await Advance(test.SkipLevelCommand.ExecuteAsync(null), TimeSpan.FromSeconds(1)); // on to the solid level

        Assert.Equal("'Tree' is still busy sending; its lights may still be on.", test.Notice);
        Assert.False(test.IsRunning);
        Assert.Equal(0, Volatile.Read(ref hung.SolidColors)); // nothing was sent over the send that hangs
        Assert.Equal(0, Volatile.Read(ref hung.OffCalls));
        gate.SetResult();
    }

    private static readonly DeviceInfo Wall = new("bb", "virtual", "10.0.0.2", "Wall", 20, ColorFormat.Rgb);

    private async Task Advance(Task running, TimeSpan step)
    {
        while (!running.IsCompleted)
        {
            _time.Advance(step);
            await Task.Delay(1, Ct);
        }
        await running;
    }

    [Fact]
    public async Task Test_colors_shows_red_green_blue_white_then_switches_off()
    {
        Register(Tree);
        var vm = Vm();
        var item = vm.Selected = vm.Items[0];
        Assert.True(item.TestColorsCommand.CanExecute(null));

        var test = item.TestColorsCommand.ExecuteAsync(null);
        await Until(() => _tree.SentFrames.Count == 1, "red");
        Assert.Equal("Test colors", _session.HardwareOwner);
        Assert.False(item.TestColorsCommand.CanExecute(null)); // busy
        await Task.Delay(30, Ct);
        Assert.Single(_tree.SentFrames); // each color stays for ColorHold
        await Advance(test, vm.ColorHold);

        Assert.All(_tree.SentFrames, f => Assert.All(f, c => Assert.Equal(f[0], c))); // every frame is uniform
        Assert.Equal([new Rgb(1, 0, 0), new Rgb(0, 1, 0), new Rgb(0, 0, 1), Rgb.White], _tree.SentFrames.Select(f => f[0]).ToList());
        Assert.True(_tree.IsOff);
        Assert.False(item.IsBusy);
        Assert.Null(_session.HardwareOwner);
        Assert.Equal(TimeSpan.FromSeconds(0.7), vm.ColorHold);
    }

    [Fact]
    public async Task Leaving_during_the_color_test_switches_the_lights_off()
    {
        Register(Tree);
        var vm = Vm();
        var item = vm.Items[0];
        var test = item.TestColorsCommand.ExecuteAsync(null);
        await Until(() => _tree.SentFrames.Count == 1, "red");
        _time.Advance(vm.ColorHold);
        await Until(() => _tree.SentFrames.Count == 2, "green");

        await vm.LeaveAsync();

        Assert.True(test.IsCompleted);
        Assert.True(_tree.IsOff);
        Assert.False(item.IsBusy);
        Assert.Equal(2, _tree.SentFrames.Count);
        Assert.Null(_session.HardwareOwner);
        _time.Advance(vm.ColorHold * 5);
        await Task.Delay(30, Ct);
        Assert.Equal(2, _tree.SentFrames.Count); // nothing after leaving
        Assert.True(_tree.IsOff);
    }

    [Fact]
    public async Task The_color_test_lights_nothing_while_something_else_has_the_lights()
    {
        Register(Tree);
        _session.HandOverWait = TimeSpan.FromMilliseconds(30);
        var vm = Vm();
        using (await _session.AcquireAsync("Bake", Ct))
            await vm.Items[0].TestColorsCommand.ExecuteAsync(null);

        Assert.Contains("in use by Bake", vm.Items[0].Status);
        Assert.Empty(_tree.SentFrames);
        Assert.False(vm.Items[0].IsBusy);
    }

    [Fact]
    public async Task Leaving_also_ends_a_color_test_that_still_waits_for_the_lights()
    {
        var wall = new VirtualDevice("bb", 20);
        _net["10.0.0.2"] = wall;
        Register(Tree);
        Register(Wall);
        var vm = Vm();
        var first = vm.Items[0].TestColorsCommand.ExecuteAsync(null);
        await Until(() => _tree.SentFrames.Count == 1, "red on the tree");
        var second = vm.Items[1].TestColorsCommand.ExecuteAsync(null); // waits until the tree is done

        await vm.LeaveAsync();

        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.Empty(wall.SentFrames); // never lit after the screen was left
        Assert.Single(_tree.SentFrames);
        Assert.True(_tree.IsOff);
        Assert.Null(_session.HardwareOwner);
        Assert.All(vm.Items, i => Assert.False(i.IsBusy));

        // The screen is entered again: the test works as before.
        await Advance(vm.Items[1].TestColorsCommand.ExecuteAsync(null), vm.ColorHold);
        Assert.Equal(4, wall.SentFrames.Count);
        Assert.True(wall.IsOff);
    }

    [Fact]
    public async Task A_firmware_note_and_version_show_after_connecting()
    {
        _net["10.0.0.3"] = new NotedDevice(new VirtualDevice("cc", 10), "3.1.0", "note");
        var vm = Vm();
        vm.NewAddress = "10.0.0.3";
        await vm.AddCommand.ExecuteAsync(null);
        var item = Assert.Single(vm.Items);

        Assert.Equal("3.1.0", item.Firmware);
        Assert.Equal("note", item.FirmwareNote);
        Assert.True(item.IsConnected);

        // Still connected when the screen is entered again: the facts are still there.
        vm.Entered();
        item = Assert.Single(vm.Items);
        Assert.Equal(("3.1.0", "note", true), (item.Firmware, item.FirmwareNote, item.IsConnected));

        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        item.Address = "10.0.0.4";
        Assert.False(item.IsConnected);
        Assert.Contains(nameof(DeviceItemViewModel.IsConnected), raised);

        // A device without the facts (the default of the interface) shows none.
        Register(Tree);
        vm.Entered();
        await vm.Items[1].ConnectCommand.ExecuteAsync(null);
        Assert.Equal((null, null, true), (vm.Items[1].Firmware, vm.Items[1].FirmwareNote, vm.Items[1].IsConnected));
    }

    [Fact]
    public async Task A_firmware_string_from_the_network_is_shown_clipped_and_on_one_line()
    {
        _net["10.0.0.3"] = new NotedDevice(new VirtualDevice("cc", 10), "9.9\r\n" + new string('x', 200), null);
        Register(new DeviceInfo("cc", "virtual", "10.0.0.3", "Odd", 10, ColorFormat.Rgb));
        var vm = Vm();
        await vm.Items[0].ConnectCommand.ExecuteAsync(null);

        Assert.Equal("9.9  " + new string('x', 15), vm.Items[0].Firmware);
        Assert.Null(vm.Items[0].FirmwareNote);
    }

    [Fact]
    public async Task What_does_not_print_in_a_firmware_string_or_note_is_blanked_and_the_note_is_clipped()
    {
        // A right-to-left override, a zero-width space and a line separator; a tree that must not be cut in half.
        _net["10.0.0.3"] = new NotedDevice(new VirtualDevice("cc", 10), "1\u202E2\u200B3" + new string('x', 14) + "\U0001F384", new string('n', 119) + "\U0001F384\u2028y");
        Register(new DeviceInfo("cc", "virtual", "10.0.0.3", "Odd", 10, ColorFormat.Rgb));
        var vm = Vm();
        await vm.Items[0].ConnectCommand.ExecuteAsync(null);

        Assert.Equal("1 2 3" + new string('x', 14), vm.Items[0].Firmware);
        Assert.Equal(new string('n', 119), vm.Items[0].FirmwareNote);
    }

    [Fact]
    public void Device_summary_shows_the_format_in_capitals()
    {
        Register(Tree with { Format = ColorFormat.Rgb });
        Register(new DeviceInfo("ww", "virtual", "10.0.0.7", "White", 5, ColorFormat.Rgbw));
        Assert.Equal([$"{Leds} LEDs · RGB · 10.0.0.1", "5 LEDs · RGBW · 10.0.0.7"], Vm().Items.OrderBy(i => i.Info.Address).Select(i => i.Summary));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Enter_in_the_address_box_adds_the_device()
    {
        var vm = Vm();
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = new DevicesView { DataContext = vm } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var box = Assert.Single(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBox>(), b => b.Name == "AddressBox");
        box.Focus();
        box.Text = "10.0.0.1";
        Avalonia.Headless.HeadlessWindowExtensions.KeyPressQwerty(window, Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        await Until(() => vm.Items.Count == 1, "the device to be added");
        window.Close();
    }

    [AvaloniaFact]
    public async Task The_device_detail_shows_the_firmware_its_note_and_test_colors()
    {
        _net["10.0.0.3"] = new NotedDevice(new VirtualDevice("cc", 10), "3.1.0", "Firmware 3.1.0 is new to LightShow: frames or movies may not arrive.");
        Register(new DeviceInfo("cc", "virtual", "10.0.0.3", "New", 10, ColorFormat.Rgb));
        var vm = Vm();
        vm.Selected = vm.Items[0];
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = new DevicesView { DataContext = vm } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        List<Avalonia.Controls.TextBlock> Shown() => [.. window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Where(t => t.IsEffectivelyVisible)];

        Assert.DoesNotContain(Shown(), t => t.Text?.StartsWith("Firmware ") == true); // not connected: no facts yet
        await vm.Items[0].ConnectCommand.ExecuteAsync(null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        Assert.Contains(Shown(), t => t.Text == "Firmware 3.1.0");
        Assert.Contains(Shown(), t => t.Text == vm.Items[0].FirmwareNote && t.Classes.Contains("hint") && t.Classes.Contains("warn"));
        var button = Assert.Single(window.GetVisualDescendants().OfType<Avalonia.Controls.Button>(), b => b.Content as string == "Test colors");
        Assert.Same(vm.Items[0].TestColorsCommand, button.Command);
    }

    [AvaloniaFact]
    public async Task Close_in_the_frame_rate_test_view_closes_the_test()
    {
        Register(Tree);
        var vm = Vm();
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = new DevicesView { DataContext = vm } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var view = Assert.Single(window.GetVisualDescendants().OfType<FrameRateTestView>());
        var close = Assert.Single(view.GetVisualDescendants().OfType<Avalonia.Controls.Button>(), b => b.Content as string == "Close (lights off)");
        Assert.Same(vm.CloseTestCommand, close.Command);
        close.Command!.Execute(null);
        await Until(() => vm.Test == null, "the test to close");
        Assert.Null(_session.HardwareOwner);
    }

    // ---- Frame-rate test

    [Fact]
    public async Task A_failed_send_stops_the_test_without_a_result_and_start_connects_again()
    {
        var flaky = new FlakyDevice(new VirtualDevice("ff", Leds)) { FailSends = true };
        var saved = new List<FrameCostModel>();
        int revived = 0;
        var test = new FrameRateTestViewModel(flaky, Tree, saved.Add, _time, () => { revived++; flaky.FailSends = false; return Task.CompletedTask; });

        await test.StartCommand.ExecuteAsync(null);
        await Until(() => !test.IsRunning && test.Notice != null, "the test to stop");
        await test.IssuesStartHereCommand.ExecuteAsync(null); // too late: not counted

        Assert.Contains("stopped", test.Notice);
        Assert.All(test.Levels, l => Assert.Null(l.MaxGoodFps));
        Assert.Empty(saved);
        Assert.True(flaky.Inner.IsOff);
        await Until(() => test.StartCommand.CanExecute(null), "Start to be enabled again");

        await Run(test, 10, 10, 10, 10);
        Assert.Equal(1, revived);
        Assert.Single(saved);
    }

    [Fact]
    public async Task Start_is_refused_until_a_stop_has_switched_the_device_off()
    {
        var gate = new TaskCompletionSource();
        var flaky = new FlakyDevice(new VirtualDevice("ff", Leds)) { OffGate = gate.Task };
        var test = new FrameRateTestViewModel(flaky, Tree, _ => { }, _time);
        await test.StartCommand.ExecuteAsync(null);
        await Until(() => flaky.Inner.SentFrames.Count == 1, "the first frame");

        var stop = test.StopAsync();
        await Until(() => flaky.OffCalls == 1, "the stop to reach the device");
        Assert.False(test.StartCommand.CanExecute(null));
        await test.StartCommand.ExecuteAsync(null); // past the disabled button
        await test.IssuesStartHereCommand.ExecuteAsync(null);
        Assert.Same(stop, test.StopAsync()); // a second stop joins the first

        gate.SetResult();
        await stop;
        Assert.False(test.IsRunning);
        Assert.True(test.StartCommand.CanExecute(null));
        Assert.True(flaky.Inner.IsOff);
        _time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50, Ct);
        Assert.Single(flaky.Inner.SentFrames); // no second output was started
        Assert.All(test.Levels, l => Assert.Null(l.MaxGoodFps));
    }

    [Theory]
    [InlineData(47, 30, 18, 9, 55)]
    [InlineData(60, 1, 2, 59, 31)]
    public async Task Each_level_records_the_rate_below_the_slider_and_fit_and_save_stores_the_model(params int[] maxGood)
    {
        Register(Tree);
        var vm = Vm();
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        var test = vm.Test!;
        Assert.Equal(5, test.Levels.Count);
        Assert.Empty(_tree.SentFrames); // opening the test lights nothing
        Assert.False(test.FitAndSaveCommand.CanExecute(null));

        int Sent() => _tree.SentFrames.Count + _tree.SolidColors.Count;
        int sent = 0;
        await test.StartCommand.ExecuteAsync(null);
        for (int i = 0; i < 5; i++)
        {
            Assert.Same(test.Levels[i], test.Current);
            Assert.Equal(FrameRateTestViewModel.StartFps, test.Fps); // every level starts slowly
            Assert.False(test.StillFineCommand.CanExecute(null));    // only at 60
            await Until(() => Sent() > sent, $"level {i} to light up"); // the clock stands still: one frame per level
            sent = Sent();
            Assert.Equal(i == 4, _tree.SolidColors.Count > 0); // LED levels never take the solid-color path, not even at 100 %
            await Record(test, maxGood[i]);
            Assert.Equal(maxGood[i], test.Levels[i].MaxGoodFps);
        }

        Assert.False(test.IsRunning); // after the last level the lights go off and the results wait for Fit & save
        Assert.True(_tree.IsOff);
        Assert.Null(_ws.LoadRegistry().Find("aa")!.Timing);

        await test.FitAndSaveCommand.ExecuteAsync(null);
        var expected = FrameCostModel.Fit([(5, maxGood[0]), (25, maxGood[1]), (50, maxGood[2]), (100, maxGood[3])], maxGood[4]);
        Assert.Equal(expected, test.Model);
        Assert.Equal(expected, _ws.LoadRegistry().Find("aa")!.Timing);
        Assert.Equal(expected, vm.Items[0].Info.Timing);
    }

    [Fact]
    public async Task Skipped_levels_keep_the_earlier_values_and_frames_only_has_no_solid_level()
    {
        var old = new FrameCostModel(11, 0.3, 40, 7);
        Register(Tree with { Timing = old });
        var vm = Vm();
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        var test = vm.Test!;

        await Run(test, null, null, null, null, null); // nothing measured: nothing to save
        Assert.Null(test.Model);
        Assert.Equal(old, _ws.LoadRegistry().Find("aa")!.Timing);

        await Run(test, null, null, null, null, 20); // only the solid level
        Assert.Equal(old with { SolidColorMs = 50 }, _ws.LoadRegistry().Find("aa")!.Timing);

        // Issues already at the lowest rate count as 1 fps. Fit & save in the middle of a run ends it, lights off.
        await test.StartCommand.ExecuteAsync(null);
        test.Fps = 0; // clamped
        Assert.Equal(1, test.Fps);
        await test.IssuesStartHereCommand.ExecuteAsync(null);
        Assert.Equal(1, test.Levels[0].MaxGoodFps);
        Assert.True(test.IsRunning);
        await test.FitAndSaveCommand.ExecuteAsync(null);
        Assert.False(test.IsRunning);
        Assert.True(_tree.IsOff);
        Assert.Equal(FrameCostModel.Fit([(5, 1)], null) with { SolidColorMs = 50, ModeSwitchMs = 7 }, _ws.LoadRegistry().Find("aa")!.Timing);

        await vm.CloseTestCommand.ExecuteAsync(null);
        vm.Items[0].FramesOnly = true;
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Test!.Levels.Count);
    }

    [Fact]
    public async Task Frames_go_out_at_the_rate_of_the_slider_and_a_change_applies_at_once()
    {
        var test = new FrameRateTestViewModel(_tree, Tree, _ => { }, _time);
        await test.StartCommand.ExecuteAsync(null);
        Assert.Equal(5, test.Fps);

        async Task Next(int n, TimeSpan period)
        {
            await Task.Delay(30, Ct);
            Assert.Equal(n - 1, _tree.SentFrames.Count); // nothing goes out before its time
            _time.Advance(period);
            await Until(() => _tree.SentFrames.Count == n, $"frame {n}");
        }

        await Until(() => _tree.SentFrames.Count == 1, "the first frame");
        await Next(2, TimeSpan.FromSeconds(1.0 / 5));
        await Next(3, TimeSpan.FromSeconds(1.0 / 5));

        _time.Advance(TimeSpan.FromMilliseconds(100)); // half a period at 5 fps
        await Task.Delay(30, Ct);
        Assert.Equal(3, _tree.SentFrames.Count);
        test.Fps = 20; // 50 ms a frame: the next one is overdue now
        await Until(() => _tree.SentFrames.Count == 4, "the frame after the slider moved");
        await Next(5, TimeSpan.FromSeconds(1.0 / 20));
        await Next(6, TimeSpan.FromSeconds(1.0 / 20));

        // 5 % of the LEDs blink white, the rest stays off: exactly 5 LEDs change from frame to frame.
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal(i % 2 == 0 ? 5 : 0, _tree.SentFrames[i].Count(c => c == Rgb.White));
            Assert.Equal(Leds, _tree.SentFrames[i].Count(c => c == Rgb.White || c == Rgb.Black));
        }
        Assert.Empty(_tree.SolidColors);
        await test.StopAsync();
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task Leaving_the_screen_stops_the_output_and_switches_the_device_off()
    {
        Register(Tree);
        var shell = App.ConfigureServices(_ws, new AppSettings()).WithOwnClock(_ws)
            .AddSingleton(s => new OutputEngine(s.GetRequiredService<DeviceSession>(), _time, a => a())) // a plain [Fact]: no UI thread to post to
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
        var shell = TestShell.Create(_ws, new AppSettings());
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = new MainView { DataContext = shell } };
        window.Show();
        var vm = (DevicesViewModel)shell.CurrentPage;
        vm.Selected = vm.Items[0];
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var view = Assert.Single(window.GetVisualDescendants().OfType<DevicesView>());
        Assert.Contains(view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(), t => t.Text == vm.Items[0].TimingText);
    }

    [AvaloniaFact]
    public async Task The_slider_of_the_frame_rate_test_sets_the_rate()
    {
        Register(Tree);
        var vm = Vm();
        await vm.Items[0].TestCommand.ExecuteAsync(null);
        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = new DevicesView { DataContext = vm } };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var slider = Assert.Single(window.GetVisualDescendants().OfType<Avalonia.Controls.Slider>());
        Assert.Equal(FrameRateTestViewModel.StartFps, slider.Value);
        slider.Value = 42;
        Assert.Equal(42, vm.Test!.Fps);
    }

    [Fact]
    public async Task A_device_list_from_a_newer_release_stays_read_only_and_untouched()
    {
        File.WriteAllText(_ws.DevicesPath, "{\"Version\":2,\"Devices\":[]}");
        byte[] before = File.ReadAllBytes(_ws.DevicesPath);
        _found.Add(new("virtual", "10.0.0.1", "Twinkly_AA"));
        var vm = Vm();

        vm.Entered();

        Assert.True(vm.IsReadOnly);
        Assert.Equal("devices.json is from a newer LightShow: the device list cannot be changed here.", vm.Notice);
        await vm.DiscoverCommand.ExecuteAsync(null);
        vm.NewAddress = "10.0.0.1";
        await vm.AddCommand.ExecuteAsync(null);
        vm.RetryCommand.Execute(null); // it is still from a newer release
        Assert.True(vm.IsReadOnly);
        Assert.Contains("newer", vm.Notice);
        Assert.False(File.Exists(_ws.DevicesPath + ".bad"));
        Assert.Equal(before, File.ReadAllBytes(_ws.DevicesPath));
    }

    [Fact]
    public async Task A_found_device_with_a_long_name_is_listed_under_one_short_line()
    {
        _net["10.0.0.9"] = new VirtualDevice("cc", 5) { Name = "Tree\n" + new string('A', 500) };
        _net["10.0.0.10"] = new VirtualDevice("dd\nee", 5); // an id no device has
        _net["10.0.0.11"] = new VirtualDevice(new string('f', 65), 5);
        var vm = Vm();

        vm.NewAddress = "10.0.0.9";
        await vm.AddCommand.ExecuteAsync(null);

        string name = Assert.Single(vm.Items).Name;
        Assert.DoesNotContain('\n', name);
        Assert.InRange(name.Length, 1, 40);
        Assert.StartsWith("Tree A", name);
        Assert.Equal(name, Assert.Single(_ws.LoadRegistry().Devices).Name);

        foreach (string address in (string[])["10.0.0.10", "10.0.0.11"])
        {
            vm.NewAddress = address;
            await vm.AddCommand.ExecuteAsync(null);
            Assert.Single(vm.Items);
            Assert.Contains(address, vm.Notice);
            Assert.DoesNotContain('\n', vm.Notice!);
            Assert.InRange(vm.Notice!.Length, 1, 120);
        }
        Assert.Single(_ws.LoadRegistry().Devices);
    }
}
