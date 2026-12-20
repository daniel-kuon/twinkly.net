namespace LightShow.Core;

/// <summary>Splits a global frame (indexed like <see cref="Installation.Leds"/>) into per-device frames in local index order.</summary>
public sealed class FrameRouter
{
    private readonly (ILightDevice Device, Rgb[] Buffer)?[] _targets; // per LED; null = device not connected
    private readonly int[] _localIndex;
    private readonly (ILightDevice Device, Rgb[] Buffer)[] _devices;

    /// <param name="inst">LED order is captured now; build a new router after changing <see cref="Installation.Leds"/>.</param>
    /// <param name="devices">Connected devices by id. LEDs of devices missing here are skipped.</param>
    public FrameRouter(Installation inst, IReadOnlyDictionary<string, ILightDevice> devices)
    {
        var byId = devices.ToDictionary(d => d.Key, d => (d.Value, new Rgb[d.Value.PixelCount]));
        _devices = [.. byId.Values];
        _targets = new (ILightDevice, Rgb[])?[inst.Leds.Count];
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

    // ponytail: buffers are reused, so calls must not overlap; allocate per call if concurrent senders appear.
    public Task SendAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
    {
        if (frame.Length != _targets.Length)
            return Task.FromException(new ArgumentException($"Frame has {frame.Length} colors, installation has {_targets.Length} LEDs.", nameof(frame)));

        var src = frame.Span;
        for (int i = 0; i < src.Length; i++)
            if (_targets[i] is var (_, buffer))
                buffer[_localIndex[i]] = src[i];

        return Task.WhenAll(_devices.Select(d => d.Device.SendFrameAsync(d.Buffer, ct)));
    }
}
