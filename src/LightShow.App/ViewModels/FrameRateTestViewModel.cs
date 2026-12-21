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

    /// <summary>The highest rate that looked right; 0 = even the lowest looked wrong; null = not measured.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Result))] public partial int? MaxGoodFps { get; set; }

    public string Result => MaxGoodFps switch
    {
        null => "not measured",
        0 => $"wrong even at {FrameRateTestViewModel.MinFps} fps (not used)",
        FrameRateTestViewModel.MaxFps => $"{FrameRateTestViewModel.MaxFps} fps or more",
        var fps => $"up to {fps} fps",
    };
}

/// <summary>
/// The visual frame-rate test of one device. For each level it plays a <see cref="FrameRateProbe"/> sequence on the
/// real lights; the user says whether it looks right, and a binary search between <see cref="MinFps"/> and
/// <see cref="MaxFps"/> finds the highest good rate in at most six answers. After the last level the rates are fitted
/// to a <see cref="FrameCostModel"/> and handed to <c>save</c>. Nothing is sent before <see cref="StartCommand"/>.
/// </summary>
public sealed partial class FrameRateTestViewModel : ObservableObject
{
    public const int MinFps = 1, MaxFps = 60;

    private const string FramesHint =
        "Blocks of LEDs step through red, green and blue. Correct: every block shows one clean color and changes evenly. " +
        "Wrong: mixed colors inside a block, flicker, or the lights stall.";
    private const string SolidHint =
        "The whole string flashes white. Correct: even flashing. Wrong: stutter, missed flashes or colors.";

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
    private DeviceOutput? _output;
    private (CancellationTokenSource Stop, Task Done)? _play;
    private int _index;      // of Current in Levels
    private int _good, _bad; // highest rate known good, lowest known bad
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
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(LooksCorrectCommand), nameof(LooksWrongCommand), nameof(SkipLevelCommand))]
    public partial TestLevel? Current { get; private set; }

    /// <summary>The rate playing now.</summary>
    [ObservableProperty] public partial int Fps { get; private set; }
    /// <summary>Which answer of the current level is being asked for (1 to 6).</summary>
    [ObservableProperty] public partial int Step { get; private set; }
    /// <summary>The model the last complete run produced.</summary>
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
            foreach (var level in Levels) level.MaxGoodFps = null;
            if (_failed && _revive != null)
            {
                int stops = _stops;
                try
                {
                    await _revive();
                }
                catch (Exception e)
                {
                    Notice = $"The device cannot be reached: {e.Message}";
                    return;
                }
                if (stops != _stops) return; // the screen was left meanwhile
            }

            _failed = false;
            var output = _output = new DeviceOutput(_device, FrameCostModel.Unlimited, _mode, _time); // unlimited: the test sets the rate
            output.Error += (id, e) =>
            {
                _failed = true;
                OnUi(() => { _ = FailAsync(output, e); });
            };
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
    private async Task FailAsync(DeviceOutput output, Exception error)
    {
        if (output != _output) return; // that run is over already
        await StopAsync();
        Notice = $"Sending to the device failed ({error.Message}). The test was stopped and nothing was saved. Press Start to try again." +
                 (Notice is { } off ? " " + off : "");
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private Task LooksCorrectAsync() => AnswerAsync(true);

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private Task LooksWrongAsync() => AnswerAsync(false);

    /// <summary>Leaves the current level unmeasured, e.g. the flashing one when someone nearby cannot bear it.</summary>
    [RelayCommand(CanExecute = nameof(IsRunning))]
    private Task SkipLevelAsync() => AnswerAsync(null);

    /// <param name="good">null = skip the level.</param>
    private async Task AnswerAsync(bool? good)
    {
        if (_answering) return;
        _answering = true;
        try
        {
            await StopPlayAsync();
            if (Current is not { } level || _stopping || _failed) return; // stopped or failed meanwhile
            if (good == true) _good = Fps;
            else if (good == false) _bad = Fps;

            if (good != null && _bad - _good > 1) PlayNext();
            else
            {
                if (good != null) level.MaxGoodFps = _good;
                await BeginLevelAsync(_index + 1);
            }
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
            await FinishAsync();
            return;
        }

        Current = Levels[_index = index];
        (_good, _bad, Step) = (MinFps - 1, MaxFps + 1, 0);
        PlayNext();
    }

    private void PlayNext()
    {
        Fps = (_good + _bad) / 2;
        Step++;

        int pixels = _device.PixelCount;
        Rgb[][] frames = Current!.Fraction is { } fraction
            ? [.. FrameRateProbe.FrameSequence(pixels, fraction, frames: 3, seed: 1)] // 3 = one round through the colors
            : [.. FrameRateProbe.SolidSequence(2).Select(c => Enumerable.Repeat(c, pixels).ToArray())];
        var (output, fps, stop) = (_output!, Fps, new CancellationTokenSource());
        _play = (stop, Task.Factory.StartNew(() => Play(output, frames, fps, stop.Token), TaskCreationOptions.LongRunning));
    }

    /// <summary>Hands the frames to the output in turn, <paramref name="fps"/> times a second, until cancelled.
    /// Runs on a thread of its own (see <see cref="CoarseWait"/>). A slot that was missed is skipped, not caught up.</summary>
    private void Play(DeviceOutput output, Rgb[][] frames, int fps, CancellationToken ct)
    {
        long start = _time.GetTimestamp(), period = TimeSpan.FromSeconds(1.0 / fps).Ticks, slot = 0;
        for (int i = 0; !ct.IsCancellationRequested;)
        {
            var elapsed = _time.GetElapsedTime(start);
            var wait = TimeSpan.FromTicks(slot * period) - elapsed;
            if (wait > CoarseWait) Thread.Sleep(1);
            else if (wait > TimeSpan.Zero) Thread.Yield();
            else
            {
                output.Submit(frames[i++ % frames.Length]);
                slot = elapsed.Ticks / period + 1;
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

    private async Task FinishAsync()
    {
        await StopAsync();

        var samples = Levels.Where(l => l.Fraction != null && l.MaxGoodFps > 0)
            .Select(l => ((int)Math.Round(l.Fraction!.Value * _device.PixelCount, MidpointRounding.AwayFromZero), (double)l.MaxGoodFps!.Value)).ToList();
        double? solid = Levels.FirstOrDefault(l => l.Fraction == null && l.MaxGoodFps > 0)?.MaxGoodFps;
        if (samples.Count == 0 && solid == null)
        {
            Notice = "Nothing was measured; the device's timing is unchanged.";
            return;
        }

        // What was skipped this time keeps its earlier value. The mode-switch cost is not measured by this test.
        var fit = FrameCostModel.Fit(samples, solid);
        Model = _timing = new FrameCostModel(
            samples.Count > 0 ? fit.BaseMs : _timing?.BaseMs ?? 0,
            samples.Count > 0 ? fit.PerChangedLedMs : _timing?.PerChangedLedMs ?? 0,
            solid != null ? fit.SolidColorMs : _timing?.SolidColorMs ?? 0,
            _timing?.ModeSwitchMs ?? 0);
        _save(Model);
    }

    /// <summary>Ends the test without a result: stops sending and, if the test had lit the device, switches it off.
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
            if (_output is not { } output) return;
            await output.DisposeAsync();
            try
            {
                using var timeout = new CancellationTokenSource(DeviceOutput.StopGrace, _time);
                await _device.SetOffAsync(timeout.Token);
            }
            catch (Exception e)
            {
                Notice = $"The device could not be switched off: {e.Message}";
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
