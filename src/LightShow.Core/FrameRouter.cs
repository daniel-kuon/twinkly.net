namespace LightShow.Core;

/// <summary>
/// Splits a global frame (indexed like <see cref="Installation.Leds"/>) into per-device frames in local index order and
/// hands each to that device's <see cref="DeviceOutput"/>, which limits the rate to what the controller can show
/// (<see cref="DeviceInfo.Timing"/>) and picks the solid-color path for uniform frames (<see cref="DeviceInfo.Output"/>).
/// <para>While the router runs it owns the devices: call <see cref="StopAsync"/> before SetOff, PlayMovie or UploadMovie
/// on any of them, or the router's next frame (or keep-alive) puts the device back into real-time mode.</para>
/// </summary>
public sealed class FrameRouter : IAsyncDisposable
{
    private readonly (DeviceOutput Output, Rgb[] Buffer)?[] _targets; // per LED; null = device not connected
    private readonly int[] _localIndex;
    private readonly (DeviceOutput Output, Rgb[] Buffer)[] _devices;
    private readonly KeyValuePair<string, ILightDevice>[] _lightDevices;
    private readonly TimeProvider _time;

    /// <summary>The output stage of each connected device by id, e.g. to show sent and dropped frame counts.</summary>
    public IReadOnlyDictionary<string, DeviceOutput> Outputs { get; }

    /// <summary>A send to a device failed (device id, exception); the output retries by itself. Raised on a thread-pool
    /// thread of its own: handlers do not hold up the output and what they throw is lost.</summary>
    public event Action<string, Exception>? Error;

    /// <param name="inst">LED order and device settings are captured now; build a new router after changing them.</param>
    /// <param name="devices">Connected devices by id. LEDs of devices missing here are skipped.</param>
    /// <param name="time">Clock for the frame limiters; tests pass a fake.</param>
    public FrameRouter(Installation inst, IReadOnlyDictionary<string, ILightDevice> devices, TimeProvider? time = null)
    {
        var byId = devices.ToDictionary(d => d.Key, d =>
        {
            var info = inst.Devices.Find(i => i.Id == d.Key);
            var output = new DeviceOutput(d.Value, info?.Timing ?? FrameCostModel.Unlimited, info?.Output ?? OutputMode.Auto, time);
            output.Error += (id, e) => Error?.Invoke(id, e);
            return (output, new Rgb[d.Value.PixelCount]);
        });
        Outputs = byId.ToDictionary(d => d.Key, d => d.Value.output);
        _devices = [.. byId.Values];
        _lightDevices = [.. devices];
        _time = time ?? TimeProvider.System;
        _targets = new (DeviceOutput, Rgb[])?[inst.Leds.Count];
        _localIndex = new int[inst.Leds.Count];
        for (int i = 0; i < inst.Leds.Count; i++)
        {
            var r = inst.Leds[i].Ref;
            if (!byId.TryGetValue(r.DeviceId, out var target)) continue;
            if ((uint)r.LocalIndex >= (uint)target.Item2.Length)
                throw new ArgumentException($"LED {r} is outside device '{r.DeviceId}' ({target.Item2.Length} pixels).", nameof(inst));
            _targets[i] = target;
            _localIndex[i] = r.LocalIndex;
        }
    }

    /// <summary>Queues the frame for every device and returns; it does not wait for the devices. Send failures raise
    /// <see cref="Error"/>. Never throws: a wrong frame comes back as a faulted task. Ignored after <see cref="StopAsync"/>.</summary>
    // ponytail: buffers are reused, so calls must not overlap; allocate per call if concurrent senders appear.
    public Task SendAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
    {
        if (frame.Length != _targets.Length)
            return Task.FromException(new ArgumentException($"Frame has {frame.Length} colors, installation has {_targets.Length} LEDs.", nameof(frame)));
        if (ct.IsCancellationRequested)
            return Task.FromCanceled(ct);

        var src = frame.Span;
        for (int i = 0; i < src.Length; i++)
            if (_targets[i] is var (_, buffer))
                buffer[_localIndex[i]] = src[i];

        try
        {
            foreach (var (output, buffer) in _devices)
                output.Submit(buffer);
        }
        catch (Exception e)
        {
            return Task.FromException(e);
        }
        return Task.CompletedTask;
    }

    /// <summary>Stops all outputs for good: frames still waiting are discarded, running sends are waited for (one that
    /// hangs is cancelled after <see cref="DeviceOutput.StopGrace"/> and given as long again to end), and no frame or
    /// keep-alive goes out afterwards. Then, if <paramref name="turnOff"/>, switches off every device whose send has
    /// ended. A device still inside its send (<see cref="DeviceOutput.Abandoned"/>) is not called: the two calls would
    /// overlap, and a late frame could light it again after the switch-off.</summary>
    /// <exception cref="TimeoutException">With <paramref name="turnOff"/>: a device did not stop sending (it is named;
    /// its lights may still be on, the others are off), or one did not switch off within
    /// <see cref="DeviceOutput.StopGrace"/>. Other failures to switch off are thrown as they are, unless a device did
    /// not stop sending: then that is said first and the failure is the inner exception. The outputs are stopped
    /// either way.</exception>
    public async Task StopAsync(bool turnOff = true)
    {
        await Task.WhenAll(_devices.Select(d => d.Output.DisposeAsync().AsTask())).ConfigureAwait(false);
        if (!turnOff) return;

        string hung = string.Join(" ", Outputs.Where(o => o.Value.Abandoned).Select(o => $"'{o.Key}' did not stop sending in time; its lights may still be on."));
        try
        {
            using var timeout = new CancellationTokenSource(DeviceOutput.StopGrace, _time);
            await Task.WhenAll(_lightDevices.Where(d => !Outputs[d.Key].Abandoned).Select(d => d.Value.SetOffAsync(timeout.Token)))
                .WaitAsync(DeviceOutput.StopGrace, _time).ConfigureAwait(false); // also for a device that ignores the token
        }
        catch (Exception e) when (hung != "")
        {
            throw new TimeoutException($"{hung} Switching the other lights off failed: {e.Message}", e);
        }
        if (hung != "")
            throw new TimeoutException(hung);
    }

    /// <summary>Stops the outputs; the devices stay as they are and stay open.</summary>
    public ValueTask DisposeAsync() => new(StopAsync(turnOff: false));
}
