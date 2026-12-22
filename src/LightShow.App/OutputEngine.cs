using Avalonia.Threading;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App;

/// <summary>Where the music is, for playing a timeline in step with it.</summary>
public interface IPlaybackClock
{
    /// <summary>Seconds into the music as the player counts them (what is heard lags by the output latency).</summary>
    double PositionSeconds { get; }
}

public enum OutputStatus
{
    /// <summary>Nothing is sent; the lights are off (or were never lit).</summary>
    Stopped,
    Connected,
    /// <summary>A device stopped answering and is being connected again; the others play on.</summary>
    Reconnecting,
    /// <summary>A device could not be reached in several tries; the engine keeps trying.</summary>
    Error,
}

/// <summary>What the engine is doing, and the same in words (which device is being reconnected, why it stopped).</summary>
public sealed record OutputState(OutputStatus Status, string Text);

public enum TestPattern
{
    White,
    /// <summary>The whole installation red, green, blue, one second each.</summary>
    Colors,
    /// <summary>Every tenth LED lit, moving ten LEDs a second in installation order.</summary>
    Chase,
}

/// <summary>
/// The one place that sends live frames to real lights. <see cref="StartAsync"/> connects an installation's devices
/// (through <see cref="DeviceSession"/>); the Play and Preview methods then say what is rendered. A thread of its own
/// renders at a fixed rate and hands every frame to a <see cref="FrameRouter"/>, whose limiter decides what is sent.
/// A preview replaces what plays until it ends or is stopped. When nothing is left to play, on
/// <see cref="StopAsync"/> and on a rendering error the engine stops and switches the devices off.
/// <para>Nothing but <see cref="StartAsync"/> throws: device failures end up in <see cref="Status"/>, and a device
/// that stops answering is connected again in the background, for as long as the engine runs.</para>
/// </summary>
/// <param name="post">Runs an action on the UI thread, for the events; tests pass a direct call.</param>
public sealed class OutputEngine(DeviceSession session, TimeProvider? time = null, Action<Action>? post = null) : IAsyncDisposable
{
    private const int ReconnectTries = 5; // per round, with DeviceSession's waits in between (7.5 s in all)
    private static readonly TimeSpan RoundPause = TimeSpan.FromSeconds(8);
    private static readonly Rgb[] Primaries = [new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)];

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Action<Action> _post = post ?? (a => Dispatcher.UIThread.Post(a));
    private readonly SemaphoreSlim _starting = new(1, 1);
    private Run? _run;
    private Source? _base, _preview;
    private double _latency;
    // Cancelled and replaced by every StopAsync: a start that is connecting, or waiting behind another one, gives up.
    private CancellationTokenSource _gen = new(); // never disposed: starts hold its token
    private Rgb[]? _pendingFrame;  // rendered, not yet handed to FrameRendered
    private volatile OutputState _state = new(OutputStatus.Stopped, "");

    /// <summary>Held while a frame is rendered. Take it to change an effect, scene or timeline that is playing.</summary>
    public Lock Sync { get; } = new();

    /// <summary>Status and text as one value: read this once where both must belong together.</summary>
    public OutputState State => _state;
    public OutputStatus Status => _state.Status;
    public string StatusText => _state.Text;
    /// <summary>Raised (through <c>post</c>) after <see cref="State"/> changed.</summary>
    public event Action? StatusChanged;
    /// <summary>Raised (through <c>post</c>) with a copy of the newest rendered frame, one color per LED, e.g. for the
    /// 3D view. Frames rendered while the UI is still busy with an earlier one are skipped.</summary>
    public event Action<Rgb[]>? FrameRendered;

    public bool IsRunning => _run != null;

    /// <summary>The output stage of each device while running, e.g. for sent and dropped frame counts.</summary>
    public IReadOnlyDictionary<string, DeviceOutput>? Outputs => _run?.Router?.Outputs;

    /// <summary>How much later than <see cref="IPlaybackClock.PositionSeconds"/> the sound is heard (speaker latency);
    /// a timeline is rendered that much behind the clock. May be changed while playing.</summary>
    public double LatencySeconds
    {
        get => Volatile.Read(ref _latency);
        set => Volatile.Write(ref _latency, value);
    }

    /// <summary>Connects the installation's devices and starts the render thread; whatever played before is stopped
    /// first. Nothing is sent until a Play or Preview method is called.</summary>
    /// <param name="show">Where the groups of what will be played are looked up.</param>
    /// <param name="fps">Frames rendered per second; null = the slowest device's own frame rate.</param>
    /// <param name="owner">Who plays (the screen's title): the run holds the session's hardware lease under this name.</param>
    /// <exception cref="InvalidOperationException">The installation has no LEDs, a device does not match it, or
    /// something else is using the lights (<see cref="DeviceSession.AcquireAsync"/>).</exception>
    /// <exception cref="OperationCanceledException"><see cref="StopAsync"/> was called while the devices were being
    /// connected or while this start waited for one before it (e.g. the screen was left, the app is closing): nothing
    /// was started and the lease is not held.</exception>
    /// <remarks>Also throws what connecting a device throws; all devices must answer.</remarks>
    // ponytail: all or nothing at the start; begin with the devices that answer and reconnect the rest if that is wanted.
    public async Task StartAsync(Installation inst, Show show, double? fps = null, CancellationToken ct = default, string owner = "the live output")
    {
        var gen = Volatile.Read(ref _gen).Token; // a stop from here on is meant for this start too
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, gen);
        ct = both.Token;
        await _starting.WaitAsync(ct);
        try
        {
            await StopRunAsync();
            if (inst.Leds.Count == 0) throw new InvalidOperationException("The installation has no LEDs.");
            var lease = await session.AcquireAsync(owner, ct);
            Run? run = null;
            try
            {
                var devices = await session.ConnectAsync(inst, ct);
                double slowest = devices.Values.Select(d => d.Capabilities.MaxFps).Where(f => f > 0).DefaultIfEmpty(30).Min();
                run = new Run(inst, show, LedGeometry.From(inst), Math.Clamp(fps ?? slowest, 1, 60), lease);
                run.Router = NewRouter(run);
                // A device that logged in again by itself (the Twinkly app had taken its login) says so.
                foreach (var (id, device) in devices)
                    if (device is ILoginRecovery recovering)
                    {
                        string name = inst.Devices.Find(d => d.Id == id)?.Name ?? id;
                        void Renewed()
                        {
                            if (Status == OutputStatus.Connected) SetStatus(OutputStatus.Connected, $"'{name}' was logged out by another app and reconnected. {run!.Playing}");
                        }
                        recovering.LoginRenewed += Renewed;
                        run.Unwatch.Add(() => recovering.LoginRenewed -= Renewed);
                    }
                lock (Sync)
                {
                    if (gen.IsCancellationRequested) throw new OperationCanceledException("Stopped while connecting.");
                    _run = run;
                }
            }
            catch
            {
                foreach (var unwatch in run?.Unwatch ?? []) unwatch(); // the devices outlive a start that did not happen
                lease.Dispose();
                throw;
            }
            SetStatus(OutputStatus.Connected, run.Playing);
            var period = TimeSpan.FromSeconds(1 / run.Fps);
            var timer = _time.CreateTimer(_ => run.Tick.Set(), null, period, period);
            new Thread(() => Loop(run, timer)) { IsBackground = true, Name = "LightShow output" }.Start();
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>Plays the timeline at the clock's position minus <see cref="LatencySeconds"/>.</summary>
    /// <param name="music">Analysis of the music the clock belongs to, for music-bound effects.</param>
    public void Play(Timeline timeline, IPlaybackClock clock, MusicAnalysis? music = null) => Set(preview: false, run =>
    {
        var renderer = run.Renderer();
        if (music != null) renderer.MusicAt = music.At;
        return new Source((t, frame) =>
        {
            renderer.RenderTimeline(timeline, t, music?.At(t) ?? MusicFrame.Silent, frame);
            return true;
        }, () => Math.Max(0, clock.PositionSeconds - LatencySeconds)); // before the music starts: its first frame
    });

    /// <summary>Plays the scene from its start until something else is played.</summary>
    public void Play(Scene scene) => Set(preview: false, run =>
    {
        var renderer = run.Renderer();
        return new Source((t, frame) =>
        {
            renderer.RenderScene(scene, t, MusicFrame.Silent, frame);
            return true;
        });
    });

    public void Play(TestPattern pattern) => Set(preview: false, _ => new Source((t, frame) =>
    {
        for (int i = 0; i < frame.Length; i++)
            frame[i] = pattern switch
            {
                TestPattern.White => Rgb.White,
                TestPattern.Colors => Primaries[(int)t % 3],
                _ => (i - (int)(t * 10)) % 10 == 0 ? Rgb.White : Rgb.Black,
            };
        return true;
    }));

    /// <summary>Plays frames made by the caller (e.g. scan patterns).</summary>
    /// <param name="frameAt">Gets the seconds since this call and returns one color per LED of the installation.</param>
    public void PlayFrames(Func<double, ReadOnlyMemory<Rgb>> frameAt) => Set(preview: false, _ => new Source((t, frame) =>
    {
        frameAt(t).Span.CopyTo(frame);
        return true;
    }));

    /// <summary>Shows the effect alone for <paramref name="seconds"/>, once or over and over, in place of what plays;
    /// when it ends (or on <see cref="StopPreview"/>) that plays on. With nothing to return to, the engine stops.</summary>
    // ponytail: the effect object is the show's own, so edits show at once; trails it built up in the preview may
    // linger for a moment in the show underneath. Preview a copy if that ever shows.
    public void Preview(Effect effect, double seconds, bool loop) =>
        Preview(new Scene { Layers = [new Layer { Content = effect }] }, seconds, loop);

    /// <summary>Like <see cref="Preview(Effect, double, bool)"/> for a stack of layers, e.g. one layer with its mask.</summary>
    public void Preview(Scene scene, double seconds, bool loop) =>
        Preview(seconds, loop, renderer => (t, frame) => renderer.RenderScene(scene, t, MusicFrame.Silent, frame));

    /// <summary>Like <see cref="Preview(Effect, double, bool)"/> for a group, for its own length.</summary>
    public void Preview(GroupDefinition group, bool loop) =>
        Preview(group.Length, loop, renderer => (t, frame) => renderer.RenderTimeline(group.Content, t, MusicFrame.Silent, frame));

    private void Preview(double seconds, bool loop, Func<ShowRenderer, Action<double, Rgb[]>> make) => Set(preview: true, run =>
    {
        var render = make(run.Renderer());
        return new Source((t, frame) =>
        {
            if (t >= seconds)
            {
                if (!loop || !(seconds > 0)) return false;
                t %= seconds;
            }
            render(t, frame);
            return true;
        });
    });

    public void StopPreview()
    {
        lock (Sync) _preview = null;
    }

    /// <summary>Ignored while the engine is not running, so a late click never throws.</summary>
    private void Set(bool preview, Func<Run, Source> make)
    {
        Run? run;
        lock (Sync) run = _run;
        if (run == null) return;
        var source = make(run); // outside the lock: building a renderer must not hold up the frame being rendered
        lock (Sync)
        {
            if (_run != run) return; // stopped meanwhile
            if (preview) _preview = source;
            else _base = source;
        }
    }

    /// <summary>Stops rendering and switches the devices off; returns when that is done. Never throws: if a device
    /// could not be switched off, <see cref="StatusText"/> says so. A <see cref="StartAsync"/> that is still
    /// connecting, or waiting for one before it, gives up instead of starting afterwards.</summary>
    public Task StopAsync()
    {
        Interlocked.Exchange(ref _gen, new CancellationTokenSource()).Cancel();
        return StopRunAsync();
    }

    /// <summary>Stops what runs, for the next start: starts that are under way are left alone.</summary>
    private async Task StopRunAsync()
    {
        Run? run;
        lock (Sync) run = _run;
        if (run == null) return;
        run.Stop.Cancel();
        await run.Done.Task;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>The render thread of one run, from <see cref="StartAsync"/> to lights off.</summary>
    // ponytail: paced by a timer, which is as coarse as the OS makes it (about 15 ms on Windows). Show time is read
    // from the clock for every frame, so that only jitters. Spin for the last stretch (as FrameRateTestViewModel
    // does) if frames need to be evenly spaced.
    private void Loop(Run run, ITimer timer)
    {
        string end = "Stopped. The lights are off.";
        try
        {
            end = Play(run, timer);
        }
        catch (Exception e)
        {
            end = $"Stopped: {e.Message}";
        }
        finally
        {
            // Whatever happened on this thread: the engine is free again, and whoever waits in StopAsync goes on.
            try
            {
                foreach (var unwatch in run.Unwatch) unwatch();
                lock (Sync)
                {
                    if (_run == run) (_run, _base, _preview) = (null, null, null);
                }
                run.Lease.Dispose();
                SetStatus(OutputStatus.Stopped, end);
            }
            finally
            {
                run.Done.TrySetResult();
            }
        }
    }

    /// <summary>Renders and sends until the run is stopped or has nothing left to play, then switches the lights off.</summary>
    /// <returns>How it ended, for the status.</returns>
    private string Play(Run run, ITimer timer)
    {
        var frame = new Rgb[run.Inst.Leds.Count];
        const string off = "Stopped. The lights are off.";
        string end = off;
        using (timer)
        {
            WaitHandle[] wake = [run.Stop.Token.WaitHandle, run.Tick];
            for (bool played = false; WaitHandle.WaitAny(wake) != 0;)
            {
                bool has;
                try
                {
                    lock (Sync) has = Render(frame);
                }
                catch (Exception e)
                {
                    end = $"Stopped: {e.Message}";
                    break;
                }
                if (!has)
                {
                    if (played) break; // the last thing to play ended
                    continue;          // started, nothing chosen yet
                }
                played = true;
                _ = run.Router?.SendAsync(frame); // returns once queued; failures come through the router's Error
                // Only one post is under way at a time; it delivers whatever frame is the newest when it runs.
                if (FrameRendered != null && Interlocked.Exchange(ref _pendingFrame, frame.ToArray()) == null)
                    _post(() =>
                    {
                        if (Interlocked.Exchange(ref _pendingFrame, null) is { } newest) FrameRendered?.Invoke(newest);
                    });
            }
        }

        run.Stop.Cancel();
        Task[] reconnects;
        lock (Sync) reconnects = [.. run.Reconnects]; // none is added after the cancel
        try
        {
            Task.WaitAll(reconnects); // they end on the cancel and never fault
            run.Router?.StopAsync(turnOff: true).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            end = $"The lights could not be switched off: {e.Message}";
        }
        // Devices that were being reconnected are in no router, but may be lit: one try each, whatever comes of it.
        // Not one that was still inside a send when its router was stopped: the two calls would overlap.
        string[] failed, hung;
        lock (Sync)
        {
            hung = [.. run.Failed.Where(run.Hung.Contains)];
            failed = [.. run.Failed.Except(hung)];
        }
        try
        {
            Task.WaitAll([.. failed.Select(id => TurnOffAsync(id))]);
        }
        catch (Exception) { /* TurnOffAsync does not throw; a device that throws synchronously might */ }
        if (hung.Length > 0) // added to what went wrong before, if anything did
            end = NetText.OneLine((end == off ? "The lights could not be switched off:" : end) + " "
                                  + string.Join(" ", hung.Select(id => $"'{id}' did not stop sending in time; its lights may still be on.")), 120, "…");
        return end;
    }

    private async Task TurnOffAsync(string id)
    {
        try
        {
            if (session.Find(id) is not { } device) return;
            using var timeout = new CancellationTokenSource(DeviceOutput.StopGrace, _time);
            await device.SetOffAsync(timeout.Token).WaitAsync(DeviceOutput.StopGrace, _time); // also for a device that ignores the token
        }
        catch (Exception) { /* it does not answer: nothing more to do for it */ }
    }

    /// <summary>Renders what plays now; false if nothing does. Called under <see cref="Sync"/>.</summary>
    private bool Render(Rgb[] frame)
    {
        while ((_preview ?? _base) is { } source)
        {
            if (source.Start < 0) source.Start = _time.GetTimestamp();
            if (source.Render(source.Clock?.Invoke() ?? _time.GetElapsedTime(source.Start).TotalSeconds, frame)) return true;
            if (source == _preview) _preview = null; // ended: back to what played before
            else _base = null;
        }
        return false;
    }

    private FrameRouter NewRouter(Run run)
    {
        var devices = new Dictionary<string, ILightDevice>();
        lock (Sync)
            foreach (var info in run.Inst.Devices)
                if (!run.Failed.Contains(info.Id) && session.Find(info.Id) is { } device)
                    devices[info.Id] = device;
        var router = new FrameRouter(run.Inst, devices, _time);
        router.Error += (id, _) => // on a pool thread
        {
            lock (Sync)
            {
                if (run.Router != router || run.Stop.IsCancellationRequested || !run.Failed.Add(id)) return;
                var info = run.Inst.Devices.Find(d => d.Id == id)!;
                run.Reconnects.Add(Task.Run(() => ReconnectAsync(run, info)));
            }
        };
        return router;
    }

    /// <summary>Takes the device out of the output, connects it again (for as long as it takes) and puts it back.</summary>
    private async Task ReconnectAsync(Run run, DeviceInfo info)
    {
        var ct = run.Stop.Token;
        try
        {
            SetStatus(OutputStatus.Reconnecting, $"'{info.Name}' does not answer; reconnecting…");
            await SwapRouterAsync(run); // device calls must not overlap, and the other devices play on meanwhile
            while (true)
            {
                try
                {
                    await session.ReconnectAsync(info.Id, ReconnectTries, ct).WaitAsync(ct); // a connect that ignores its token must not hold up the stop
                    if (session.Find(info.Id) is { } device && device.PixelCount != info.PixelCount)
                        throw new InvalidOperationException($"it now reports {device.PixelCount} LEDs, the installation expects {info.PixelCount}");
                    break;
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    SetStatus(OutputStatus.Error, $"'{info.Name}' cannot be reached ({e.Message}); still trying.");
                }
                await Task.Delay(RoundPause, _time, ct);
            }

            bool allBack;
            lock (Sync)
            {
                run.Failed.Remove(info.Id);
                run.Hung.Remove(info.Id);
                allBack = run.Failed.Count == 0;
            }
            await SwapRouterAsync(run);
            if (allBack) SetStatus(OutputStatus.Connected, run.Playing);
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested) SetStatus(OutputStatus.Error, $"'{info.Name}': {e.Message}");
        }
    }

    /// <summary>Replaces the router by one for the devices that answer now. A router cannot change its devices.</summary>
    private async Task SwapRouterAsync(Run run)
    {
        await run.Swapping.WaitAsync();
        try
        {
            if (run.Router is { } old)
            {
                await old.StopAsync(turnOff: false);
                lock (Sync) run.Hung.UnionWith(old.Outputs.Where(o => o.Value.Abandoned).Select(o => o.Key));
            }
            run.Router = NewRouter(run);
        }
        finally
        {
            run.Swapping.Release();
        }
    }

    private void SetStatus(OutputStatus status, string text)
    {
        _state = new OutputState(status, text);
        _post(() => StatusChanged?.Invoke());
    }

    /// <param name="render">Fills the frame for a time in seconds; false = this source has ended.</param>
    /// <param name="clock">The time to render; null = seconds since the source first rendered.</param>
    private sealed class Source(Func<double, Rgb[], bool> render, Func<double>? clock = null)
    {
        public Func<double, Rgb[], bool> Render => render;
        public Func<double>? Clock => clock;
        public long Start = -1;
    }

    private sealed class Run(Installation inst, Show show, LedGeometry geometry, double fps, IDisposable lease)
    {
        public Installation Inst => inst;
        /// <summary>The session's hardware lease, held from the start to lights off.</summary>
        public IDisposable Lease => lease;
        public readonly List<Action> Unwatch = []; // takes this run's handlers off the devices
        public double Fps => fps;
        public string Playing => $"Playing on {inst.Leds.Count} LEDs.";
        public readonly CancellationTokenSource Stop = new(); // never disposed: reconnects hold its token
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly SemaphoreSlim Swapping = new(1, 1);
        public readonly HashSet<string> Failed = [];  // devices being reconnected (under Sync)
        public readonly HashSet<string> Hung = [];    // devices whose send had not ended when their router was stopped (under Sync)
        public readonly List<Task> Reconnects = [];   // (under Sync)
        public volatile FrameRouter? Router;
        public readonly AutoResetEvent Tick = new(false); // not disposed: a timer callback may still be on its way after the end

        /// <summary>A renderer of its own for each thing played: one renderer plays one thing at a time.</summary>
        public ShowRenderer Renderer() => new(show, geometry) { LiveMode = true };
    }
}
