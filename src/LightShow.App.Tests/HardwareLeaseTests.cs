using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class HardwareLeaseTests
{
    private readonly VirtualDevice _device = new("dev", 8);
    private readonly DeviceSession _session;
    private readonly Installation _inst;

    public HardwareLeaseTests()
    {
        _session = new DeviceSession((_, _) => _device) { HandOverWait = TimeSpan.FromMilliseconds(50) };
        _inst = Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "Tree", 8, ColorFormat.Rgb)]);
    }

    [Fact]
    public async Task Two_owners_never_hold_the_lease_together_and_the_second_is_told_who_has_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var bake = await _session.AcquireAsync("Bake", ct);
        Assert.Equal("Bake", _session.HardwareOwner);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _session.AcquireAsync("Scan", ct));
        Assert.Contains("in use by Bake", refused.Message);
        bake.Dispose();
        bake = await _session.AcquireAsync("Bake", ct, "cancel it on the Bake screen");
        Assert.Contains("in use by Bake — cancel it on the Bake screen", (await Assert.ThrowsAsync<InvalidOperationException>(() => _session.AcquireAsync("Scan", ct))).Message);

        // One that comes while the owner is finishing gets it as soon as that is done.
        _session.HandOverWait = TimeSpan.FromSeconds(10);
        var waiting = _session.AcquireAsync("Scan", ct);
        Assert.False(waiting.IsCompleted);
        bake.Dispose();
        bake.Dispose(); // twice is once
        using (await waiting) Assert.Equal("Scan", _session.HardwareOwner);
        Assert.Null(_session.HardwareOwner);

        using var cancel = new CancellationTokenSource();
        using var held = await _session.AcquireAsync("Bake", ct);
        var cancelled = _session.AcquireAsync("Scan", cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
    }

    [Fact]
    public async Task The_output_engine_holds_the_lease_from_start_to_lights_off_and_does_not_start_into_someone_elses()
    {
        var ct = TestContext.Current.CancellationToken;
        var engine = new OutputEngine(_session, post: a => a());
        using (await _session.AcquireAsync("Bake", ct))
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StartAsync(_inst, new Show(), 10, ct, "Effects"));
            Assert.Contains("in use by Bake", refused.Message);
            Assert.False(engine.IsRunning);
            Assert.Empty(_device.SentFrames);
        }

        await engine.StartAsync(_inst, new Show(), 10, ct, "Effects");
        Assert.Equal("Effects", _session.HardwareOwner);
        Assert.Contains("in use by Effects", (await Assert.ThrowsAsync<InvalidOperationException>(() => _session.AcquireAsync("Scan", ct))).Message);
        await engine.StartAsync(_inst, new Show(), 10, ct, "Music"); // the engine's own next run takes over
        Assert.Equal("Music", _session.HardwareOwner);
        await engine.StopAsync();
        Assert.Null(_session.HardwareOwner);
        (await _session.AcquireAsync("Scan", ct)).Dispose();
    }

    private sealed class SlowPage(string title, List<string> log) : PageViewModel(title)
    {
        public TaskCompletionSource Left { get; } = new();
        public override void Entered() => log.Add("enter " + Title);
        public override async Task LeaveAsync()
        {
            log.Add("leaving " + Title);
            await Left.Task;
            log.Add("left " + Title);
        }
    }

    [Fact]
    public async Task The_next_screen_is_entered_only_when_the_one_before_has_stopped()
    {
        var log = new List<string>();
        SlowPage a = new("A", log), b = new("B", log), c = new("C", log);
        var shell = new ShellViewModel([a, b, c], new StartupInfo());
        Assert.Equal(["enter A"], log);

        shell.NavigateCommand.Execute("B");
        Assert.Equal(b, shell.CurrentPage); // shown at once, but not usable yet
        Assert.True(shell.IsLeaving);
        Assert.False(shell.CanInteract);
        Assert.Equal(["enter A", "leaving A"], log);
        a.Left.SetResult();
        Assert.Equal(["enter A", "leaving A", "left A", "enter B"], log);
        Assert.True(shell.CanInteract);

        // Moving on before the leave is done: C waits for both, B is not entered again.
        log.Clear();
        shell.NavigateCommand.Execute("C");
        shell.NavigateCommand.Execute("A");
        Assert.Equal(["leaving B", "leaving C"], log);
        c.Left.SetResult();
        Assert.True(shell.IsLeaving);
        b.Left.SetResult();
        Assert.Equal(["leaving B", "leaving C", "left C", "left B", "enter A"], log);
        Assert.False(shell.IsLeaving);
        await shell.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_screen_that_hangs_while_leaving_does_not_lock_the_app()
    {
        var log = new List<string>();
        SlowPage a = new("A", log), b = new("B", log), c = new("C", log);
        var startup = new StartupInfo();
        var shell = new ShellViewModel([a, b, c], startup) { LeaveWait = TimeSpan.FromMilliseconds(50) };

        shell.NavigateCommand.Execute("B"); // A never finishes leaving
        Assert.True(shell.IsLeaving);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (shell.IsLeaving)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "The shell stayed locked.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.Equal(["enter A", "leaving A", "enter B"], log);
        Assert.True(shell.CanInteract);
        Assert.Contains("'A' is taking long to stop", startup.Notice);

        // The hung leave is not waited for a second time.
        b.Left.SetResult();
        shell.NavigateCommand.Execute("C");
        Assert.False(shell.IsLeaving);
        Assert.Equal("enter C", log[^1]);
    }

    private sealed class HangingDevice : ILightDevice
    {
        public string Id => "hang";
        public string Name => "hang";
        public int PixelCount => 8;
        public ColorFormat ColorFormat => ColorFormat.Rgb;
        public DeviceCapabilities Capabilities { get; } = new(true, false, 0, 0);
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => Task.CompletedTask;
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => Task.CompletedTask;
        public Task PlayMovieAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(CancellationToken ct = default) => new TaskCompletionSource().Task; // ignores the token, too
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task On_the_way_out_every_connected_device_is_switched_off_within_the_limit_even_if_one_hangs()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = new DeviceSession((_, address) => address == "hang" ? new HangingDevice() : _device);
        await session.ConnectAsync("virtual", "dev", ct: ct);
        await session.ConnectAsync("virtual", "hang", ct: ct);
        await _device.SendFrameAsync(new Rgb[8], ct); // lit by something that is not the output engine (Identify, a scan)
        Assert.False(_device.IsOff);

        var shell = new ShellViewModel([new PageViewModel("A")], new StartupInfo(), new OutputEngine(session, post: a => a()), session: session);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        shell.LightsOffNow(TimeSpan.FromMilliseconds(300));
        Assert.True(_device.IsOff);
        Assert.InRange(sw.ElapsedMilliseconds, 0, 3000);
    }
}
