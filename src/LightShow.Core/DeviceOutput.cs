namespace LightShow.Core;

/// <summary>
/// The output stage of one device: takes frames at any rate and sends only as many as the controller can show
/// (<see cref="FrameCostModel"/>), always the newest one. Uniform frames go out over the device's solid-color path
/// when it has one. Thread-safe; calls to the device never overlap.
/// </summary>
/// <remarks>
/// After a send the controller is taken to be busy for the cost of what was sent: <see cref="FrameCostModel.FrameMs"/>
/// of the LEDs whose encoded bytes differ from the frame sent before, or <see cref="FrameCostModel.SolidColorMs"/>,
/// plus <see cref="FrameCostModel.ModeSwitchMs"/> if the send switched between frames and solid color. Frames submitted
/// meanwhile replace each other. A frame equal to what the device shows is not sent again, except once a second while
/// in real-time mode, because real-time devices fall back to their own program when frames stop.
/// </remarks>
public sealed class DeviceOutput : IAsyncDisposable
{
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ILightDevice _device;
    private readonly ISolidColorOutput? _solidOutput;
    private readonly FrameCostModel _model;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly int _bytesPerLed;
    private readonly Rgb[] _latest;      // newest submitted frame
    private readonly Rgb[] _sending;     // the device's copy while a send runs
    private readonly byte[] _latestBytes, _sentBytes;
    private bool _hasFrame, _unsent, _busy, _sentValid, _disposed;
    private bool? _solid;                // path of the last send; null before the first
    private long _lastSendAt;
    private TimeSpan _cost;              // how long the controller is busy with the last send
    private Task _send = Task.CompletedTask;
    private int _framesSent, _framesDropped, _solidColorSends;
    private volatile Exception? _lastError;

    /// <param name="device">Must be connected. Not disposed by this class.</param>
    /// <param name="time">Clock and timers; tests pass a fake.</param>
    public DeviceOutput(ILightDevice device, FrameCostModel model, OutputMode mode, TimeProvider? time = null)
    {
        _device = device;
        _solidOutput = mode == OutputMode.Auto ? device as ISolidColorOutput : null;
        _model = model;
        _time = time ?? TimeProvider.System;
        _bytesPerLed = ColorEncoder.BytesPerLed(device.ColorFormat);
        _latest = new Rgb[device.PixelCount];
        _sending = new Rgb[device.PixelCount];
        _latestBytes = new byte[device.PixelCount * _bytesPerLed];
        _sentBytes = new byte[_latestBytes.Length];
        _timer = _time.CreateTimer(_ => Pump(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Real-time frames the device took (keep-alive repeats included).</summary>
    public int FramesSent => Volatile.Read(ref _framesSent);
    /// <summary>Submitted frames replaced by a newer one before their turn came.</summary>
    public int FramesDropped => Volatile.Read(ref _framesDropped);
    /// <summary>Uniform frames the device took over its solid-color path.</summary>
    public int SolidColorSends => Volatile.Read(ref _solidColorSends);
    /// <summary>Why the last send failed; null once a send works again. A failed frame is not retried by itself:
    /// the next <see cref="Submit"/> sends again.</summary>
    public Exception? LastError => _lastError;

    /// <summary>Hands over the newest frame and returns at once; the frame is copied. It is sent as soon as the device
    /// is free, unless a newer one arrives first.</summary>
    public void Submit(ReadOnlySpan<Rgb> frame)
    {
        if (frame.Length != _latest.Length)
            throw new ArgumentException($"Frame has {frame.Length} colors, device '{_device.Id}' has {_latest.Length} LEDs.", nameof(frame));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_unsent) _framesDropped++;
            frame.CopyTo(_latest);
            ColorEncoder.Encode(frame, _device.ColorFormat, _latestBytes);
            _hasFrame = _unsent = true;
        }
        Pump();
    }

    /// <summary>Sends the newest frame if it is due, else sets the timer for when it will be.</summary>
    // ponytail: the timer is as coarse as the OS makes it (about 15 ms on Windows); submits also pump, so at render
    // rate the delay stays under one render frame. Use a dedicated high-resolution wait if that ever shows.
    private void Pump()
    {
        Task<Task> start;
        lock (_gate)
        {
            if (_busy || _disposed || !_hasFrame) return;

            bool solid = _solidOutput != null && _latest.Length > 0
                && _latestBytes.AsSpan(_bytesPerLed).SequenceEqual(_latestBytes.AsSpan(0, _latestBytes.Length - _bytesPerLed));
            bool switching = _solid is { } was && was != solid;
            int changed = _sentValid ? ChangedLeds() : _latest.Length;
            long now = _time.GetTimestamp();
            var since = _time.GetElapsedTime(_lastSendAt, now);

            var wait = _solid == null ? TimeSpan.Zero : _cost - since;
            if (_sentValid && !switching && changed == 0)
            {
                _unsent = false; // the device shows it already
                if (solid) return; // color mode holds the color by itself
                if (KeepAlive - since > wait) wait = KeepAlive - since;
            }
            if (wait > TimeSpan.Zero)
            {
                _timer.Change(wait, Timeout.InfiniteTimeSpan);
                return;
            }

            _latest.CopyTo(_sending, 0);
            _latestBytes.CopyTo(_sentBytes, 0);
            _sentValid = true;
            _unsent = false;
            _cost = TimeSpan.FromMilliseconds((solid ? _model.SolidColorMs : _model.FrameMs(changed)) + (switching ? _model.ModeSwitchMs : 0));
            _lastSendAt = now;
            _solid = solid;
            _busy = true;
            start = new Task<Task>(() => SendAsync(solid));
            _send = start.Unwrap();
        }
        start.RunSynchronously(TaskScheduler.Default); // outside the lock: the device call may take its time
    }

    private async Task SendAsync(bool solid)
    {
        Exception? error = null;
        try
        {
            await (solid ? _solidOutput!.SetSolidColorAsync(_sending[0], _stop.Token) : _device.SendFrameAsync(_sending, _stop.Token)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            error = e;
        }

        lock (_gate)
        {
            _busy = false;
            _lastError = error;
            if (error != null) _sentValid = false; // unknown what the device shows: the next frame counts as all-new
            else if (solid) _solidColorSends++;
            else _framesSent++;
        }
        if (error == null)
            Pump(); // a frame that came in meanwhile, or the keep-alive timer
    }

    private int ChangedLeds()
    {
        int changed = 0;
        for (int i = 0; i < _latestBytes.Length; i += _bytesPerLed)
            if (!_latestBytes.AsSpan(i, _bytesPerLed).SequenceEqual(_sentBytes.AsSpan(i, _bytesPerLed)))
                changed++;
        return changed;
    }

    /// <summary>Stops sending (a frame still waiting is discarded) and waits for a running send to end.</summary>
    public async ValueTask DisposeAsync()
    {
        Task send;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            send = _send;
        }
        _timer.Dispose();
        _stop.Cancel();
        await send.ConfigureAwait(false); // never faults: SendAsync catches
        _stop.Dispose();
    }
}
