using System.Collections.Concurrent;
using LightShow.Core;

namespace LightShow.App;

/// <summary>Makes the (not yet connected) driver object for a device, e.g. <c>("twinkly", "192.168.1.5")</c>.</summary>
public delegate ILightDevice DeviceFactory(string driver, string address);

/// <summary>The devices the app is connected to, by id. Every screen takes its devices from here, so one controller is
/// only ever driven through one object.</summary>
public sealed class DeviceSession(DeviceFactory create, TimeProvider? time = null) : IAsyncDisposable
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromMilliseconds(500), LastRetry = TimeSpan.FromSeconds(8);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1); // one connect at a time
    private readonly ConcurrentDictionary<string, (ILightDevice Device, string Address)> _devices = new();

    /// <summary>The connected device with this id, or null.</summary>
    public ILightDevice? Find(string id) => _devices.TryGetValue(id, out var d) ? d.Device : null;

    /// <summary>A snapshot of the connected devices by id, as <see cref="FrameRouter"/> takes them.</summary>
    public IReadOnlyDictionary<string, ILightDevice> Connected => _devices.ToDictionary(d => d.Key, d => d.Value.Device);

    /// <summary>Connects to the device at <paramref name="address"/>. A device that is already connected at that
    /// address is returned as it is, without talking to it.</summary>
    /// <param name="expectedId">The id the device must have; null takes whatever answers (discovery, add by address).</param>
    /// <param name="attempts">Tries before giving up; see <see cref="ReconnectAsync"/> for the waits between them.</param>
    /// <exception cref="InvalidOperationException">Another device than <paramref name="expectedId"/> answers at the address.</exception>
    public async Task<ILightDevice> ConnectAsync(string driver, string address, string? expectedId = null, int attempts = 1, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (expectedId != null && _devices.TryGetValue(expectedId, out var have) && have.Address == address)
                return have.Device;

            var device = create(driver, address);
            try
            {
                await RetryAsync(() => device.ConnectAsync(ct), attempts, ct);
                if (expectedId != null && device.Id != expectedId)
                    throw new InvalidOperationException($"The device at {address} is '{device.Name}' ({device.Id}), not the expected one. Search for devices to find its new address.");
            }
            catch
            {
                await device.DisposeAsync();
                throw;
            }

            if (_devices.TryGetValue(device.Id, out var old))
            {
                if (old.Address == address)
                {
                    await device.DisposeAsync(); // others may hold the one that was there first
                    return old.Device;
                }
                await old.Device.DisposeAsync(); // the device moved to a new address
            }
            _devices[device.Id] = (device, address);
            return device;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Connects a known device again (e.g. after the Twinkly phone app took its login away), keeping the same
    /// object. A failed try is repeated after 0.5 s, then after twice as long each time up to 8 s.</summary>
    /// <remarks>Device calls must not overlap: stop the output to the device first.</remarks>
    /// <exception cref="KeyNotFoundException">No device with this id is connected.</exception>
    public async Task ReconnectAsync(string id, int attempts = 5, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var device = Find(id) ?? throw new KeyNotFoundException($"Device '{id}' is not connected.");
            await RetryAsync(() => device.ConnectAsync(ct), attempts, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets and closes the device; nothing happens if it is not connected.</summary>
    public async Task DisconnectAsync(string id)
    {
        if (_devices.TryRemove(id, out var d)) await d.Device.DisposeAsync();
    }

    private async Task RetryAsync(Func<Task> connect, int attempts, CancellationToken ct)
    {
        var wait = FirstRetry;
        for (int i = 1; ; i++)
        {
            try
            {
                await connect();
                return;
            }
            // A timeout inside the driver also comes as a cancellation; only the caller's own one ends the tries.
            catch (Exception) when (i < attempts && !ct.IsCancellationRequested) { }

            await Task.Delay(wait, _time, ct);
            wait = wait * 2 < LastRetry ? wait * 2 : LastRetry;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string id in _devices.Keys) await DisconnectAsync(id);
    }
}
