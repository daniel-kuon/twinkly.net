using System.Diagnostics;
using LightShow.Core;
using LightShow.Effects;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

public sealed class OutputEngineTests
{
    private const int Leds = 8;
    private const double Fps = 4; // 0.25 s a frame: exact in binary, so frame times compare exactly
    private static readonly Rgb Red = new(1, 0, 0), Green = new(0, 1, 0), Blue = new(0, 0, 1);

    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly Dictionary<string, ILightDevice> _net = [];
    private readonly List<Rgb[]> _frames = [];
    private readonly List<OutputStatus> _statuses = [];
    private readonly DeviceSession _session;
    private readonly OutputEngine _engine;

    public OutputEngineTests()
    {
        _net["dev"] = _device;
        _session = new DeviceSession((_, address) => _net[address], _time);
        _engine = new OutputEngine(_session, _time, a => a());
        _engine.FrameRendered += f => { lock (_frames) _frames.Add(f); };
        _engine.StatusChanged += () => { lock (_statuses) _statuses.Add(_engine.Status); };
    }

    private int Rendered { get { lock (_frames) return _frames.Count; } }
    private Rgb Last { get { lock (_frames) return _frames[^1][0]; } }
    private int Sent => _device.SentFrames.Count + _device.SolidColors.Count;

    private Task Start(string owner = "the live output") => _engine.StartAsync(
        Installation.CreateUnscanned(_net.Values.Select(d => new DeviceInfo(d.Id, "virtual", d.Id, d.Id, d.PixelCount, ColorFormat.Rgb))),
        new Show(), Fps, TestContext.Current.CancellationToken, owner);

    private static async Task Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for: " + what);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Lets one frame time pass and waits for the frame it brings.</summary>
    private async Task Step()
    {
        int before = Rendered;
        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => Rendered > before, "the next frame");
    }

    private async Task StepUntil(Func<bool> condition, string what)
    {
        for (int i = 0; !condition(); i++)
        {
            Assert.True(i < 400, "Never happened: " + what);
            await Step();
            await Task.Delay(2, TestContext.Current.CancellationToken); // lets reconnect steps get to their next wait
        }
    }

    private static Solid Color(Rgb color) => new() { Color = color };
    private static Scene SceneOf(Rgb color) => new() { Layers = [new Layer { Content = Color(color) }] };

    /// <summary>The first color for <paramref name="each"/> seconds, then the second for as long.</summary>
    private static Timeline TwoColors(Rgb first, Rgb second, double each) => new()
    {
        Length = 2 * each,
        Tracks = [new Track { Clips = [new Clip { Start = 0, Duration = each, Content = Color(first) }, new Clip { Start = each, Duration = each, Content = Color(second) }] }],
    };

    /// <summary>A device that tells when it had to log in again, as the Twinkly driver does.</summary>
    private sealed class RecoveringDevice(VirtualDevice inner) : ILightDevice, ILoginRecovery
    {
        public event Action? LoginRenewed;
        public void Renew() => LoginRenewed?.Invoke();
        public bool Watched => LoginRenewed != null;
        public string Id => inner.Id;
        public string Name => inner.Name;
        public int PixelCount => inner.PixelCount;
        public ColorFormat ColorFormat => inner.ColorFormat;
        public DeviceCapabilities Capabilities => inner.Capabilities;
        public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => inner.SendFrameAsync(frame, ct);
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
        public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
        public Task SetOffAsync(CancellationToken ct = default) => inner.SetOffAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task A_device_that_logged_in_again_by_itself_shows_as_reconnected_in_the_status()
    {
        var device = new RecoveringDevice(_device);
        _net["dev"] = device;
        await Start();
        _engine.Play(SceneOf(Red));
        await Step();
        Assert.DoesNotContain("reconnected", _engine.StatusText);

        device.Renew(); // the Twinkly app had taken the login; the driver got a new one
        Assert.Equal(OutputStatus.Connected, _engine.Status);
        Assert.Contains("'dev' was logged out by another app and reconnected", _engine.StatusText);
        await Step(); // and it plays on
        Assert.Equal(Red, Last);

        await _engine.StopAsync();
        Assert.False(device.Watched); // the run let go of the device
    }

    private sealed class Clock : IPlaybackClock
    {
        public double PositionSeconds { get; set; }
    }

    [Fact]
    public async Task A_timeline_follows_the_music_clock_minus_the_latency()
    {
        var clock = new Clock { PositionSeconds = 0.5 };
        await Start();
        _engine.Play(TwoColors(Red, Green, 1), clock);

        await Step();
        Assert.Equal(Red, Last);
        await Step(); // engine time passes, the music does not
        Assert.Equal(Red, Last);

        clock.PositionSeconds = 1.25;
        await Step();
        Assert.Equal(Green, Last);

        _engine.LatencySeconds = 0.5; // the sound heard now is from 0.75 s
        await Step();
        Assert.Equal(Red, Last);
        await _engine.StopAsync();
    }

    [Fact]
    public async Task A_preview_played_once_ends_and_gives_way_to_what_played_before()
    {
        await Start();
        _engine.Play(SceneOf(Red));
        await Step();
        Assert.Equal(Red, Last);

        _engine.Preview(Color(Blue), seconds: 0.5, loop: false);
        await Step();
        Assert.Equal(Blue, Last);
        await Step();
        Assert.Equal(Blue, Last);
        await Step(); // 0.5 s after the preview began
        Assert.Equal(Red, Last);
        Assert.True(_engine.IsRunning);
        Assert.Equal(OutputStatus.Connected, _engine.Status);
        await _engine.StopAsync();
    }

    [Fact]
    public async Task A_preview_with_nothing_to_return_to_ends_with_the_lights_off()
    {
        await Start();
        _engine.Preview(Color(Blue), seconds: 0.5, loop: false);
        await Step();
        await Step();
        Assert.True(_engine.IsRunning);

        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => !_engine.IsRunning, "the engine to stop");
        Assert.True(_device.IsOff);
        Assert.Equal(OutputStatus.Stopped, _engine.Status);
    }

    [Fact]
    public async Task A_looping_preview_repeats_until_it_is_stopped()
    {
        await Start();
        _engine.Play(SceneOf(Blue));
        _engine.Preview(new GroupDefinition { Length = 0.5, Content = TwoColors(Red, Green, 0.25) }, loop: true);

        foreach (var expected in new[] { Red, Green, Red, Green, Red })
        {
            await Step();
            Assert.Equal(expected, Last);
        }

        _engine.StopPreview();
        await Step();
        Assert.Equal(Blue, Last);
        await _engine.StopAsync();
    }

    [Fact]
    public async Task A_device_that_fails_is_reconnected_while_the_engine_and_the_other_devices_play_on()
    {
        var bad = new Flaky(new VirtualDevice("bad", Leds));
        _net["bad"] = bad;
        await Start();
        _engine.Play(TestPattern.Chase);
        await Step();
        await Until(() => bad.Inner.SentFrames.Count > 0 && _device.SentFrames.Count > 0, "both devices to get a frame");

        bad.Down = true;
        await StepUntil(() => _engine.Status == OutputStatus.Reconnecting, "reconnecting");
        int good = _device.SentFrames.Count, rendered = Rendered;
        await StepUntil(() => _engine.Status == OutputStatus.Error, "error after the first round of tries");
        Assert.True(bad.Connects >= 5);
        Assert.True(Rendered > rendered);
        Assert.True(_device.SentFrames.Count > good, "the healthy device stopped getting frames");
        Assert.True(_engine.IsRunning);

        bad.Down = false;
        await StepUntil(() => _engine.Status == OutputStatus.Connected, "connected again");
        int before = bad.Inner.SentFrames.Count;
        await Step();
        await Until(() => bad.Inner.SentFrames.Count > before, "the device to get frames again");
        lock (_statuses) Assert.Equal(OutputStatus.Connected, _statuses[^1]);

        await _engine.StopAsync();
        Assert.True(bad.Inner.IsOff);
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task Stopping_while_a_device_is_being_reconnected_switches_that_device_off_too()
    {
        var bad = new Flaky(new VirtualDevice("bad", Leds));
        _net["bad"] = bad;
        await Start();
        _engine.Play(TestPattern.Chase);
        await Step();
        await Until(() => bad.Inner.SentFrames.Count > 0, "the device to be lit");
        bad.Down = true;
        await StepUntil(() => _engine.Status == OutputStatus.Reconnecting, "reconnecting");
        bad.Down = false; // answers again, but the next try to connect is still some time off
        Assert.False(bad.Inner.IsOff);

        await _engine.StopAsync();

        Assert.True(bad.Inner.IsOff);
        Assert.True(_device.IsOff);
        Assert.Equal(new OutputState(OutputStatus.Stopped, "Stopped. The lights are off."), _engine.State);
    }

    [Fact]
    public async Task A_stop_while_the_devices_are_being_connected_keeps_the_engine_from_starting()
    {
        var gate = new TaskCompletionSource();
        var slow = new Flaky(new VirtualDevice("slow", Leds)) { ConnectGate = gate.Task };
        _net["slow"] = slow;
        var start = Start();
        await Until(() => slow.Connects > 0, "the connect to begin");

        await _engine.StopAsync(); // e.g. the window closes
        gate.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.False(_engine.IsRunning);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, Rendered);
        Assert.Empty(slow.Inner.SentFrames);
    }

    [Fact]
    public async Task A_start_waiting_behind_another_is_cancelled_by_stop_and_holds_no_lease()
    {
        var gate = new TaskCompletionSource();
        var slow = new Flaky(new VirtualDevice("slow", Leds)) { ConnectGate = gate.Task };
        _net["slow"] = slow;
        var a = Start("A");
        await Until(() => slow.Connects > 0, "the first start to connect");
        var b = Start("B"); // waits its turn behind A

        await _engine.StopAsync(); // e.g. the screen is left

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)); // at once: it never took the lights
        gate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        Assert.Null(_session.HardwareOwner);
        Assert.False(_engine.IsRunning);
        Assert.Equal(1, slow.Connects);

        await Start("C"); // and the engine starts as before
        Assert.Equal("C", _session.HardwareOwner);
        await _engine.StopAsync();
    }

    [Fact]
    public async Task A_device_that_hangs_in_a_send_while_it_is_reconnected_is_not_switched_off_over_it()
    {
        var bad = new Flaky(new VirtualDevice("bad", Leds));
        _net["bad"] = bad;
        using var hold = new ManualResetEventSlim();
        // Holds the reconnect back before it stops the old output, so that the device's own retry gets in first.
        _engine.StatusChanged += () => { if (_engine.Status == OutputStatus.Reconnecting) hold.Wait(TimeSpan.FromSeconds(10)); };
        await Start();
        _engine.Play(TestPattern.Chase);
        await Step();
        await Until(() => bad.Inner.SentFrames.Count > 0, "the device to be lit");

        bad.Down = true;
        await StepUntil(() => _engine.Status == OutputStatus.Reconnecting, "reconnecting");
        var gate = new TaskCompletionSource();
        bad.SendGate = gate.Task; // the retry never returns, whatever its token says
        await StepUntil(() => Volatile.Read(ref bad.Hanging) > 0, "a send to hang");
        hold.Set();
        await StepUntil(() => bad.Connects > 1, "the old output to be given up"); // twice DeviceOutput.StopGrace

        await _engine.StopAsync();

        Assert.Equal(0, Volatile.Read(ref bad.OffCalls)); // not while it is inside the send
        Assert.True(_device.IsOff);
        Assert.Contains("'bad' did not stop sending in time; its lights may still be on.", _engine.StatusText);
        gate.SetResult();
    }

    [Fact]
    public async Task A_reconnect_that_ignores_cancellation_does_not_hold_up_the_stop()
    {
        var bad = new Flaky(new VirtualDevice("bad", Leds));
        _net["bad"] = bad;
        await Start();
        _engine.Play(TestPattern.Chase);
        await Step();
        await Until(() => bad.Inner.SentFrames.Count > 0, "the device to be lit");
        var gate = new TaskCompletionSource();
        bad.ConnectGate = gate.Task; // the next connect never returns, whatever its token says
        bad.Down = true;
        await StepUntil(() => bad.Connects > 1, "the reconnect to hang in the connect");

        await _engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
        Assert.Null(_session.HardwareOwner);
        gate.SetResult();
    }

    [Fact]
    public async Task What_is_said_about_hung_devices_is_added_to_an_earlier_failure_and_clipped()
    {
        string[] ids = [new string('a', 30), new string('b', 30)];
        Flaky[] bad = [.. ids.Select(id => new Flaky(new VirtualDevice(id, Leds)))];
        var deaf = new Flaky(new VirtualDevice("deaf", Leds));
        foreach (var d in bad.Append(deaf)) _net[d.Id] = d;
        using var hold = new ManualResetEventSlim();
        _engine.StatusChanged += () => { if (_engine.Status == OutputStatus.Reconnecting) hold.Wait(TimeSpan.FromSeconds(10)); };
        await Start();
        _engine.Play(TestPattern.Chase);
        await Step();
        await Until(() => bad.All(d => d.Inner.SentFrames.Count > 0), "the devices to be lit");

        foreach (var d in bad) d.Down = true;
        await StepUntil(() => _engine.Status == OutputStatus.Reconnecting, "reconnecting");
        var gate = new TaskCompletionSource();
        foreach (var d in bad) d.SendGate = gate.Task;
        await StepUntil(() => bad.All(d => Volatile.Read(ref d.Hanging) > 0), "both to hang in a send");
        hold.Set();
        await StepUntil(() => bad.All(d => d.Connects > 1), "the old outputs to be given up");
        deaf.OffFails = true; // and a third one cannot be switched off

        await _engine.StopAsync();

        Assert.All(bad, d => Assert.Equal(0, Volatile.Read(ref d.OffCalls)));
        string text = _engine.StatusText;
        Assert.StartsWith("The lights could not be switched off: no answer '", text); // the earlier failure stays
        Assert.Contains(text[49], "ab");
        Assert.Equal(120, text.Length);
        Assert.EndsWith("…", text);
        gate.SetResult();
    }

    [Fact]
    public async Task A_timeline_shows_its_first_frame_while_the_latency_puts_it_before_the_start()
    {
        await Start();
        _engine.LatencySeconds = 0.5;
        _engine.Play(TwoColors(Red, Green, 1), new Clock { PositionSeconds = 0.25 });

        await Step();

        Assert.Equal(Red, Last); // rendered at 0, not at -0.25 where nothing plays
        await _engine.StopAsync();
    }

    [Fact]
    public async Task Frames_rendered_while_the_ui_is_busy_are_skipped_and_the_newest_is_delivered()
    {
        var posts = new List<Action>();
        var delivered = new List<Rgb[]>();
        var engine = new OutputEngine(new DeviceSession((_, address) => _net[address], _time), _time, a => { lock (posts) posts.Add(a); });
        engine.FrameRendered += delivered.Add;
        await engine.StartAsync(Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "dev", Leds, ColorFormat.Rgb)]),
            new Show(), Fps, TestContext.Current.CancellationToken);
        var clock = new Clock();
        engine.Play(TwoColors(Red, Green, 1), clock);

        int sent = Sent;
        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => Sent > sent, "the red frame");
        clock.PositionSeconds = 1;
        sent = Sent;
        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => Sent > sent, "the green frame");
        await engine.StopAsync();

        Action[] pending;
        lock (posts) pending = [.. posts];
        foreach (var action in pending) action();
        Assert.Equal(Green, Assert.Single(delivered)[0]);
    }

    [Fact]
    public async Task Disposing_switches_the_devices_off_and_nothing_is_sent_afterwards()
    {
        await Start();
        Assert.Equal(0, Sent); // starting lights nothing
        _engine.Play(TestPattern.Chase);
        for (int i = 0; i < 3; i++) await Step();
        await Until(() => Sent > 0, "frames at the device");
        Assert.False(_device.IsOff);

        await _engine.DisposeAsync();

        Assert.True(_device.IsOff);
        Assert.False(_engine.IsRunning);
        Assert.Equal(OutputStatus.Stopped, _engine.Status);
        int sent = Sent, rendered = Rendered;
        _time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(sent, Sent);
        Assert.Equal(rendered, Rendered);
        Assert.True(_device.IsOff);
        _engine.Play(TestPattern.White); // a late click is ignored
        Assert.False(_engine.IsRunning);
    }

    [Fact]
    public async Task A_frame_that_cannot_be_rendered_stops_the_engine_with_the_lights_off_instead_of_throwing()
    {
        await Start();
        _engine.PlayFrames(_ => new Rgb[Leds + 1]);

        _time.Advance(TimeSpan.FromSeconds(1 / Fps));
        await Until(() => !_engine.IsRunning, "the engine to stop");
        Assert.StartsWith("Stopped: ", _engine.StatusText);
        Assert.True(_device.IsOff);
    }

    [Fact]
    public async Task Closing_the_app_stops_the_engine_whatever_screen_is_showing()
    {
        await Start();
        _engine.Play(TestPattern.White);
        await Step();
        var shell = new ViewModels.ShellViewModel([new ViewModels.PageViewModel("Other")], new StartupInfo(), _engine);

        await shell.ShutdownAsync();

        Assert.False(_engine.IsRunning);
        Assert.True(_device.IsOff);
    }

    /// <summary>Plays on a real device for 5 s. Skipped unless LIGHTSHOW_TWINKLY_IP is set. Leaves the device off.</summary>
    [Fact]
    public async Task Hardware_plays_an_effect_and_stop_switches_the_device_off()
    {
        string? ip = Environment.GetEnvironmentVariable("LIGHTSHOW_TWINKLY_IP");
        Assert.SkipWhen(string.IsNullOrEmpty(ip), "LIGHTSHOW_TWINKLY_IP is not set.");
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        await using var session = new DeviceSession((_, address) => new Twinkly.TwinklyDevice(address, http));
        var device = await session.ConnectAsync("twinkly", ip!, ct: TestContext.Current.CancellationToken);
        var engine = new OutputEngine(session, post: a => a());
        var inst = Installation.CreateUnscanned([new DeviceInfo(device.Id, "twinkly", ip!, device.Name, device.PixelCount, device.ColorFormat)]);

        await engine.StartAsync(inst, new Show(), ct: TestContext.Current.CancellationToken);
        engine.Play(new Scene { Layers = [new Layer { Content = new Chase() }] });
        await Task.Delay(5000, TestContext.Current.CancellationToken);
        var output = engine.Outputs!.Values.Single();
        string sent = $"{device.Name}: {device.PixelCount} LEDs, {device.Capabilities.MaxFps} fps; sent {output.FramesSent}, dropped {output.FramesDropped}, errors {output.ErrorCount}";
        await engine.StopAsync();

        TestContext.Current.TestOutputHelper?.WriteLine($"{sent}; {engine.StatusText}");
        Assert.Equal("Stopped. The lights are off.", engine.StatusText);
        Assert.True(output.FramesSent > 30, sent);
        Assert.Equal(0, output.ErrorCount);
    }

    /// <summary>A device without a solid-color path that can be switched to not answering.</summary>
    private sealed class Flaky(VirtualDevice inner) : ILightDevice
    {
        public volatile bool Down, OffFails;
        /// <summary>While set, a send does not return before it completes, whatever its token says.</summary>
        public volatile Task? SendGate;
        public int Connects, Hanging, OffCalls;
        /// <summary>Connecting does not return before this completes.</summary>
        public Task ConnectGate = Task.CompletedTask;
        public VirtualDevice Inner => inner;
        public string Id => inner.Id;
        public string Name => inner.Name;
        public int PixelCount => inner.PixelCount;
        public ColorFormat ColorFormat => inner.ColorFormat;
        public DeviceCapabilities Capabilities => inner.Capabilities;

        private Task Try(Func<Task> call) => Down ? Task.FromException(new IOException("no answer")) : call();
        public async Task ConnectAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Connects);
            await ConnectGate;
            await Try(() => inner.ConnectAsync(ct));
        }
        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) =>
            SendGate is { } gate ? HangAsync(gate) : Try(() => inner.SendFrameAsync(frame, ct));
        private async Task HangAsync(Task gate)
        {
            Interlocked.Increment(ref Hanging);
            await gate.ConfigureAwait(false);
        }
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => inner.UploadMovieAsync(frames, fps, ct);
        public Task PlayMovieAsync(CancellationToken ct = default) => inner.PlayMovieAsync(ct);
        public Task SetOffAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref OffCalls);
            return OffFails ? Task.FromException(new IOException("no answer")) : Try(() => inner.SetOffAsync(ct));
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
