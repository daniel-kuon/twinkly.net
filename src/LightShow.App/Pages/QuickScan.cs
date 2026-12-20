using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Scanning;
using LightShow.Scanning.Reconstruction;
using LightShow.Twinkly;

namespace LightShow.App.Pages;

/// <summary>Opens the drivers for registry devices. Tests override it to hand out virtual devices.</summary>
// ponytail: Twinkly only and no shared connections; replace with the device session service once the devices screen has one.
public class DeviceAccess
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>A driver for the device, not connected yet.</summary>
    public virtual ILightDevice Open(DeviceInfo d) =>
        d.Driver == TwinklyDiscovery.Driver ? new TwinklyDevice(d.Address, Http)
        : throw new NotSupportedException($"No driver '{d.Driver}' for device '{d.Name}'.");

    /// <summary>Asks the device at this address what it is. Does not light it.</summary>
    public virtual async Task<DeviceInfo> ProbeAsync(string address, CancellationToken ct = default)
    {
        await using var device = new TwinklyDevice(address, Http);
        await device.ConnectAsync(ct);
        return new DeviceInfo(device.Id, TwinklyDiscovery.Driver, address, device.Name, device.PixelCount, device.ColorFormat);
    }

    public virtual async Task<IReadOnlyList<string>> DiscoverAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var found = new List<string>();
        await foreach (var d in new TwinklyDiscovery().DiscoverAsync(timeout, ct)) found.Add(d.Address);
        return found;
    }

    /// <summary>Connects every device of the installation, keyed by <see cref="DeviceInfo.Id"/>. All or nothing.</summary>
    public async Task<Dictionary<string, ILightDevice>> ConnectAllAsync(Installation inst, CancellationToken ct = default)
    {
        var devices = new Dictionary<string, ILightDevice>();
        try
        {
            foreach (var info in inst.Devices)
            {
                var device = Open(info);
                devices[info.Id] = device;
                await device.ConnectAsync(ct);
                if (device.PixelCount != info.PixelCount)
                    throw new InvalidOperationException($"'{info.Name}' reports {device.PixelCount} LEDs, the installation expects {info.PixelCount}.");
            }
            return devices;
        }
        catch
        {
            foreach (var d in devices.Values) await d.DisposeAsync();
            throw;
        }
    }
}

public sealed record InstallationChoice(string Id, string Name)
{
    public override string ToString() => Name;

    /// <summary>The readable installations of the workspace; unreadable ones are left out.</summary>
    public static List<InstallationChoice> Load(Workspace ws)
    {
        var list = new List<InstallationChoice>();
        foreach (string id in ws.InstallationIds())
            try { list.Add(new InstallationChoice(id, ws.LoadInstallation(id).Name)); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        return list;
    }
}

/// <summary>The wall (2D) scan from one camera position: light patterns, capture, decode, place.</summary>
public static class QuickScan
{
    /// <summary>Lights the installation with all-on, all-off, the code patterns and all-on again, taking one camera frame of
    /// each, then fills <see cref="Installation.Leds"/> with flat positions. The devices are switched off afterwards, also
    /// on failure or cancellation. The installation is changed only on success; saving it is the caller's job.</summary>
    /// <param name="hold">How long each pattern is shown before its picture is taken (two more camera frames are skipped
    /// on top). Raise it if the camera or the controller lags.</param>
    /// <param name="brightness">0..1; lower it if the LEDs bloom into each other in the camera image.</param>
    /// <returns>How many LEDs the camera identified.</returns>
    public static async Task<int> ScanWallAsync(Installation inst, DeviceAccess access, ICameraSource camera, float wallWidth,
        TimeSpan hold, float brightness, Action<string>? progress = null, CancellationToken ct = default)
    {
        if (inst.Leds.Count == 0) throw new InvalidOperationException("The installation has no LEDs. Add a device first.");
        if (!(wallWidth > 0)) throw new ArgumentException("The wall width must be above zero.");
        var codes = CodeBook.Create(inst.Leds.Count);

        progress?.Invoke("Connecting…");
        var devices = await access.ConnectAllAsync(inst, ct);
        StopCapture capture;
        // Full frames only and no rate limit: the solid-color path may differ in brightness from real-time frames.
        var router = new FrameRouter(new Installation
        {
            Devices = [.. inst.Devices.Select(d => d with { Output = OutputMode.FramesOnly, Timing = null })], Leds = inst.Leds,
        }, devices);
        try
        {
            var frame = new Rgb[codes.Count];
            int shot = 0, shots = codes.Bits + 3;
            async Task<GrayImage> Shot(Func<int, bool> on)
            {
                progress?.Invoke($"Capturing {++shot}/{shots}…");
                var lit = Rgb.White * Math.Clamp(brightness, 0.02f, 1f);
                for (int i = 0; i < frame.Length; i++) frame[i] = on(i) ? lit : Rgb.Black;
                await router.SendAsync(frame, ct);
                await Task.WhenAll(router.Outputs.Values.Select(o => o.WhenIdleAsync()));
                if (router.Outputs.Values.FirstOrDefault(o => o.LastError != null) is { } failed)
                    throw new IOException($"Sending to the lights failed: {failed.LastError!.Message}", failed.LastError);
                await Task.Delay(hold, ct);
                await camera.NextFrameAsync(ct); // may have been exposed before the change
                return await camera.NextFrameAsync(ct);
            }

            var allOn = await Shot(_ => true);
            var allOff = await Shot(_ => false);
            var patterns = new GrayImage[codes.Bits];
            for (int bit = 0; bit < patterns.Length; bit++)
            {
                var lit = codes.PatternFrame(bit);
                patterns[bit] = await Shot(i => lit[i]);
            }
            capture = new StopCapture(allOn, allOff, patterns, await Shot(_ => true));
        }
        finally
        {
            try { await router.StopAsync(turnOff: true); }
            catch (Exception e) { progress?.Invoke($"The lights could not be switched off: {e.Message}"); }
            foreach (var d in devices.Values) await d.DisposeAsync();
        }

        progress?.Invoke("Decoding…");
        var seen = await Task.Run(() => StopDecoder.Decode(capture, codes), ct);
        var result = Reconstructor.Solve2D(seen, wallWidth);
        if (!result.Success)
            throw new InvalidOperationException($"No LED could be identified ({result.Error}) Check that the camera sees the lights, " +
                                                "the room is not too bright, and try a lower brightness or a longer hold time.");
        inst.Leds = LedAssessor.Assess([.. inst.Leds.Select(l => l.Ref)], result, ScanMode.Wall2D);
        inst.Mode = ScanMode.Wall2D;
        inst.Calibration = null;
        inst.NeedsRescan = false;
        float top = inst.Leds.Max(l => l.Position.Y);
        if (top > 0) inst.Height = top;
        return seen.ById.Count;
    }
}
