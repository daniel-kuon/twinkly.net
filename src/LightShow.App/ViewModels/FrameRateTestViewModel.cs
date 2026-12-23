using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.Core;

namespace LightShow.App.ViewModels;

/// <summary>One row of the frame-rate test: a share of the LEDs changing every frame, or solid-color flashes.</summary>
/// <param name="fraction">Share of the LEDs that change per frame; null = the solid-color path.</param>
public sealed partial class TestLevel(string label, double? fraction) : ObservableObject
{
    public string Label => label;
    public double? Fraction => fraction;

    /// <summary>The highest rate that looked right; null = not measured.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Result))] public partial int? MaxGoodFps { get; set; }

    public string Result => MaxGoodFps switch
    {
        null => "not measured",
        FrameRateTestViewModel.MaxFps => $"{FrameRateTestViewModel.MaxFps} fps or more",
        var fps => $"up to {fps} fps",
    };
}

/// <summary>
/// The visual frame-rate test of one device. For each level it plays a <see cref="FrameRateProbe"/> sequence (LEDs
/// blinking white) on the real lights at the rate of the <see cref="Fps"/> slider, which the user raises until LEDs
/// show colors or the pattern breaks; <see cref="IssuesStartHereCommand"/> or <see cref="StillFineCommand"/> records
/// the level's highest good rate and moves on. <see cref="FitAndSaveCommand"/> fits what was recorded to a
/// <see cref="FrameCostModel"/> and hands it to <c>save</c>. Nothing is sent before <see cref="StartCommand"/>.
/// </summary>
public sealed partial class FrameRateTestViewModel : ObservableObject
{
    public const int MinFps = 1, MaxFps = 60, StartFps = 5;

    private const string FramesHint =
        "The LEDs of this row blink white, all others stay dark. Raise the slider slowly. As soon as any LED shows a color " +
        "(red, green, blue, a yellow tint), LEDs stay lit or dark out of step, or the blinking stutters, press Issues start here.";
    private const string SolidHint =
        "The whole string flashes white. Raise the slider slowly. As soon as you see colors, missed flashes or stutter, " +
        "press Issues start here.";

    // Timers and sleeps are as coarse as the OS makes them (about 15 ms on Windows), too coarse to pace 60 fps:
    // the player sleeps while the next frame is further away than this and spins for the rest.
    private static readonly TimeSpan CoarseWait = TimeSpan.FromMilliseconds(20);

    private readonly ILightDevice _device;
    private readonly OutputMode _mode;
    private readonly Action<FrameCostModel> _save;
    private readonly Func<Task>? _revive;
    private readonly TimeProvider _time;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private FrameCostModel? _timing;
    private (DeviceOutput Output, OutputMode Mode)? _output;
    private (CancellationTokenSource Stop, Task Done)? _play;
    private int _index;      // of Current in Levels
    private int _fps = StartFps;
    private bool _answering; // an answer is being taken; a second click meanwhile is dropped
    private bool _starting, _stopping;
    private Task _stop = Task.CompletedTask;
    private int _stops;             // counts StopAsync calls, so a Start that was waiting notices it was stopped
    private volatile bool _failed;  // a send failed (set on the output's thread): answers no longer count

    /// <param name="device">Connected.</param>
    /// <param name="save">Stores the fitted model with the device.</param>
    /// <param name="revive">Connects the device again; run by Start after a run that ended with a send failure.</param>
    public FrameRateTestViewModel(ILightDevice device, DeviceInfo info, Action<FrameCostModel> save, TimeProvider? time = null, Func<Task>? revive = null)
    {
        _revive = revive;
        _device = device;
        _mode = info.Output;
        _timing = info.Timing;
        _save = save;
        _time = time ?? TimeProvider.System;
        DeviceName = info.Name;
        Levels =
        [
            .. new[] { 0.05, 0.25, 0.5, 1 }.Select(f => new TestLevel($"{f:P0} of the LEDs change", f)),
            // Without the solid-color path uniform frames are ordinary frames, already covered by the levels above.
            .. device is ISolidColorOutput && _mode == OutputMode.Auto ? new[] { new TestLevel("Whole string flashes (solid color)", null) } : [],
        ];
    }

    public string DeviceName { get; }
    public IReadOnlyList<TestLevel> Levels { get; }

    /// <summary>The level playing now; null while the test is not running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(Hint))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(IssuesStartHereCommand), nameof(StillFineCommand), nameof(SkipLevelCommand))]
    public partial TestLevel? Current { get; private set; }

    /// <summary>The rate the pattern plays at; a change takes effect with the next frame.</summary>
    public int Fps
    {
        get => _fps; // also read by the player's thread: a stale value there only delays the change by one look
        set
        {
            if (SetProperty(ref _fps, Math.Clamp(value, MinFps, MaxFps))) StillFineCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>The model the last Fit &amp; save stored.</summary>
    [ObservableProperty] public partial FrameCostModel? Model { get; private set; }
    [ObservableProperty] public partial string? Notice { get; private set; }

    public bool IsRunning => Current != null;
    /// <summary>What to look for at the current level.</summary>
    public string? Hint => Current == null ? null : Current.Fraction == null ? SolidHint : FramesHint;

    [RelayCommand(CanExecute = nameof(IsStopped))]
    private async Task StartAsync()
    {
        if (!IsStopped) return; // also when called past the disabled button
        _starting = true;
        StartCommand.NotifyCanExecuteChanged();
        try
        {
            Notice = null;
            Model = null;
            ClearResults();
            if (_failed && _revive != null)
            {
                int stops = _stops;
                try
                {
                    await _revive();
                }
                catch (Exception e)
                {
                    Notice = NetText.OneLine($"The device cannot be reached: {e.Message}", 120, "…");
                    return;
                }
                if (stops != _stops) return; // the screen was left meanwhile
            }

            _failed = false;
            await BeginLevelAsync(0);
        }
        finally
        {
            _starting = false;
            StartCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Nothing of an earlier run is left: its output is closed and the device was switched off.</summary>
    private bool IsStopped => Current == null && _output == null && !_starting && !_stopping;

    /// <summary>A send failed: what the user saw is not what was asked for, so the run ends without a result.</summary>
    /// <param name="stops"><see cref="_stops"/> when the failing output was made.</param>
    private async Task FailAsync(int stops, Exception error)
    {
        if (stops != _stops || _output == null) return; // that run is over already
        await StopAsync();
        ClearResults();
        Notice = NetText.OneLine($"Sending to the device failed ({error.Message}). The test was stopped and nothing was saved. Press Start to try again." +
                 (Notice is { } off ? " " + off : ""), 120, "…");
    }

    private void ClearResults()
    {
        foreach (var level in Levels) level.MaxGoodFps = null;
        FitAndSaveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The rate on the slider is the first that looks wrong: the one below it is the level's result.</summary>
    [RelayCommand(CanExecute = nameof(IsRunning))]
    private Task IssuesStartHereAsync() => RecordAsync(Math.Max(MinFps, Fps - 1));

    /// <summary>Even the highest rate looks right. Only there, so that it cannot record a rate nobody looked at.</summary>
    [RelayCommand(CanExecute = nameof(IsAtMax))]
    private Task StillFineAsync() => RecordAsync(MaxFps);

    private bool IsAtMax => IsRunning && Fps == MaxFps;

    /// <summary>Leaves the current level unmeasured, e.g. the flashing one when someone nearby cannot bear it.</summary>
    [RelayCommand(CanExecute = nameof(IsRunning))]
    private Task SkipLevelAsync() => RecordAsync(null);

    /// <param name="maxGood">null = skip the level.</param>
    private async Task RecordAsync(int? maxGood)
    {
        if (_answering) return;
        _answering = true;
        try
        {
            await StopPlayAsync();
            if (Current is not { } level || _stopping || _failed) return; // stopped or failed meanwhile
            if (maxGood != null) level.MaxGoodFps = maxGood;
            FitAndSaveCommand.NotifyCanExecuteChanged();
            await BeginLevelAsync(_index + 1);
        }
        finally
        {
            _answering = false;
        }
    }

    private async Task BeginLevelAsync(int index)
    {
        if (index >= Levels.Count)
        {
            await StopAsync(); // lights off; the results stay for Fit & save
            return;
        }

        // The LED levels blink through uniform frames (all off, at 100 % all white), which must not take the
        // solid-color path: they get an output that sends frames only. The solid level gets the device's own mode.
        var level = Levels[index];
        var mode = level.Fraction != null ? OutputMode.FramesOnly : _mode;
        var output = _output?.Output;
        if (output == null || _output!.Value.Mode != mode)
        {
            int stops = _stops;
            if (output != null) await output.DisposeAsync();
            if (stops != _stops) return; // stopped meanwhile
            if (output is { Abandoned: true }) // still inside a send that would not end: a new output would send over it
            {
                await StopAsync();
                Notice = NetText.OneLine($"'{NetText.OneLine(DeviceName, 40)}' is still busy sending; its lights may still be on.", 120, "…");
                return;
            }
            output = new DeviceOutput(_device, FrameCostModel.Unlimited, mode, _time); // unlimited: the test sets the rate
            output.Error += (id, e) =>
            {
                _failed = true;
                OnUi(() => { _ = FailAsync(stops, e); });
            };
            _output = (output, mode);
        }

        Current = Levels[_index = index];
        Fps = StartFps;

        int pixels = _device.PixelCount;
        Rgb[][] frames = level.Fraction is { } fraction
            ? [.. FrameRateProbe.FrameSequence(pixels, fraction, frames: 2, seed: 1)] // on, off
            : [.. FrameRateProbe.SolidSequence(2).Select(c => Enumerable.Repeat(c, pixels).ToArray())];
        var stop = new CancellationTokenSource();
        _play = (stop, Task.Factory.StartNew(() => Play(output, frames, stop.Token), TaskCreationOptions.LongRunning));
    }

    /// <summary>Hands the frames to the output in turn, <see cref="Fps"/> times a second, until cancelled.
    /// Runs on a thread of its own (see <see cref="CoarseWait"/>). Frames keep their place on the time grid, so the
    /// rate does not drift; a frame that is a whole period late starts a new grid instead of being caught up.</summary>
    private void Play(DeviceOutput output, Rgb[][] frames, CancellationToken ct)
    {
        long start = _time.GetTimestamp();
        TimeSpan? last = null; // when the last frame was due
        for (int i = 0; !ct.IsCancellationRequested;)
        {
            var elapsed = _time.GetElapsedTime(start);
            var period = TimeSpan.FromSeconds(1.0 / Fps); // read every time: the slider may have moved
            var due = last + period ?? elapsed;
            var wait = due - elapsed;
            if (wait > CoarseWait) Thread.Sleep(1);
            else if (wait > TimeSpan.Zero) Thread.Yield();
            else
            {
                output.Submit(frames[i++ % frames.Length]);
                last = elapsed - due >= period ? elapsed : due;
            }
        }
    }

    private async Task StopPlayAsync()
    {
        if (_play is not var (stop, done)) return;
        _play = null;
        stop.Cancel();
        await done;
        stop.Dispose();
    }

    /// <summary>Stops the test (lights off), fits the recorded rates and stores the model with the device.</summary>
    [RelayCommand(CanExecute = nameof(HasResults))]
    private async Task FitAndSaveAsync()
    {
        await StopAsync();

        var samples = Levels.Where(l => l.Fraction != null && l.MaxGoodFps != null)
            .Select(l => ((int)Math.Round(l.Fraction!.Value * _device.PixelCount, MidpointRounding.AwayFromZero), (double)l.MaxGoodFps!.Value)).ToList();
        double? solid = Levels.FirstOrDefault(l => l.Fraction == null && l.MaxGoodFps != null)?.MaxGoodFps;
        if (samples.Count == 0 && solid == null) return; // a failure cleared the results during the stop

        // What was not measured this time keeps its earlier value. The mode-switch cost is not measured by this test.
        var fit = FrameCostModel.Fit(samples, solid);
        Model = _timing = new FrameCostModel(
            samples.Count > 0 ? fit.BaseMs : _timing?.BaseMs ?? 0,
            samples.Count > 0 ? fit.PerChangedLedMs : _timing?.PerChangedLedMs ?? 0,
            solid != null ? fit.SolidColorMs : _timing?.SolidColorMs ?? 0,
            _timing?.ModeSwitchMs ?? 0);
        _save(Model);
    }

    private bool HasResults => Levels.Any(l => l.MaxGoodFps != null);

    /// <summary>Ends the test without saving: stops sending and, if the test had lit the device, switches it off.
    /// Safe to call at any time and more than once (calls during a stop wait for that stop); never throws.
    /// Start stays disabled until the stop is complete.</summary>
    public Task StopAsync()
    {
        _stops++;
        return _stop.IsCompleted ? _stop = StopCoreAsync() : _stop;
    }

    private async Task StopCoreAsync()
    {
        _stopping = true;
        try
        {
            await StopPlayAsync();
            if (_output is not var (output, _)) return;
            await output.DisposeAsync();
            if (output.Abandoned) // still inside a send that would not end: a switch-off would overlap it
            {
                Notice = "The device did not stop sending in time; its lights may still be on.";
                return;
            }
            try
            {
                using var timeout = new CancellationTokenSource(DeviceOutput.StopGrace, _time);
                await _device.SetOffAsync(timeout.Token);
            }
            catch (Exception e)
            {
                Notice = NetText.OneLine($"The device could not be switched off: {e.Message}", 120, "…");
            }
        }
        finally
        {
            _output = null;
            _stopping = false;
            Current = null; // last: this is what enables Start again
            StartCommand.NotifyCanExecuteChanged(); // also when Current was null already
        }
    }

    private void OnUi(Action action)
    {
        if (_ui == null) action();
        else _ui.Post(_ => action(), null);
    }
}
