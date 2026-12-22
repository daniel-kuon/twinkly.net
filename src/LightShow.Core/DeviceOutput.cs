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
/// <para>A failed send raises <see cref="Error"/> and is tried again by itself, first after 100 ms, then after twice as
/// long each time up to 2 s, with whatever frame is the newest by then.</para>
/// <para>While an output is running, nobody else may call the device: dispose the output (or stop the
/// <see cref="FrameRouter"/>) before SetOff, PlayMovie or UploadMovie.</para>
/// </remarks>
public sealed class DeviceOutput : IAsyncDisposable
{
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMilliseconds(100), LastRetry = TimeSpan.FromSeconds(2);

    /// <summary>How long <see cref="DisposeAsync"/> waits for a running send before it cancels it and moves on.</summary>
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new(); // never disposed: a hung send may still hold its token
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
    private long _lastSendAt, _failedAt;
    private TimeSpan _retryIn;           // zero unless the last send failed
    private TimeSpan _cost;              // how long the controller is busy with the last send
    private Task _send = Task.CompletedTask;
    private int _framesSent, _framesDropped, _solidColorSends, _errorCount;
    private volatile Exception? _lastError;
    private volatile bool _abandoned;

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
    /// <summary>Why the last send failed; null once a send works again.</summary>
    public Exception? LastError => _lastError;
    /// <summary>Sends that failed since this output was created; never reset.</summary>
    public int ErrorCount => Volatile.Read(ref _errorCount);
    /// <summary>True when <see cref="DisposeAsync"/> gave up on a send that would not end: the device is still inside
    /// that call, so nobody else may call it (see the remarks). Stays true.</summary>
    public bool Abandoned => _abandoned;
    /// <summary>Raised once for every failed send, with the device id, on a thread-pool thread of its own: handlers do
    /// not hold up the output, may overlap, and what they throw is lost.</summary>
    public event Action<string, Exception>? Error;

    /// <summary>Hands over the newest frame and returns at once; the frame is copied. It is sent as soon as the device
    /// is free, unless a newer one arrives first. Ignored after <see cref="DisposeAsync"/>.</summary>
    public void Submit(ReadOnlySpan<Rgb> frame)
    {
        if (frame.Length != _latest.Length)
            throw new ArgumentException($"Frame has {frame.Length} colors, device '{_device.Id}' has {_latest.Length} LEDs.", nameof(frame));
        lock (_gate)
        {
            if (_disposed) return;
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
            if (_retryIn - _time.GetElapsedTime(_failedAt, now) is var retry && retry > wait) wait = retry;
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
            _send = Task.Run(() => SendAsync(solid)); // never on the caller's thread, not even the device's synchronous part
        }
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

        bool report;
        lock (_gate)
        {
            _busy = false;
            _lastError = error;
            report = error != null && !_disposed; // a send cut off by the stop is not news
            if (error != null)
            {
                _sentValid = false; // unknown what the device shows: the next frame counts as all-new
                _errorCount++;
                _failedAt = _time.GetTimestamp();
                _retryIn = _retryIn == TimeSpan.Zero ? FirstRetry : _retryIn * 2 < LastRetry ? _retryIn * 2 : LastRetry;
            }
            else
            {
                _retryIn = TimeSpan.Zero;
                if (solid) _solidColorSends++;
                else _framesSent++;
            }
        }
        Pump(); // a frame that came in meanwhile, the keep-alive timer, or the retry timer
        if (report && Error is { } handlers)
            _ = Task.Run(() => handlers(_device.Id, error!));
    }

    /// <summary>Completes when no send is running and none was started in its wake. For orderly shutdown and tests.</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task send;
            lock (_gate) send = _send;
            await send.ConfigureAwait(false); // never faults: SendAsync catches
            lock (_gate)
                if (ReferenceEquals(send, _send)) return;
        }
    }

    private int ChangedLeds()
    {
        int changed = 0;
        for (int i = 0; i < _latestBytes.Length; i += _bytesPerLed)
            if (!_latestBytes.AsSpan(i, _bytesPerLed).SequenceEqual(_sentBytes.AsSpan(i, _bytesPerLed)))
                changed++;
        return changed;
    }

    /// <summary>Stops sending for good: a frame still waiting is discarded and a running send is waited for. A send
    /// still running after <see cref="StopGrace"/> is cancelled and given as long again to end. One that ignores the
    /// cancellation is left behind, so this always returns; the output is then <see cref="Abandoned"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; // no send starts after this
        }
        _timer.Dispose();
        try
        {
            await WhenIdleAsync().WaitAsync(StopGrace, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _stop.Cancel();
            try
            {
                await WhenIdleAsync().WaitAsync(StopGrace, _time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _abandoned = true;
            }
        }
    }
}
