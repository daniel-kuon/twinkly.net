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

    /// <summary>Makes the list what the workspace has now, changing only what differs. A list that is the same is
    /// not touched: a picker bound to it would let go of its selection, and the screen would take that for a change
    /// of installation.</summary>
    public static void Reload(System.Collections.ObjectModel.ObservableCollection<InstallationChoice> list, Workspace ws)
    {
        var now = Load(ws);
        for (int i = list.Count - 1; i >= 0; i--)
            if (!now.Contains(list[i])) list.RemoveAt(i);
        for (int i = 0; i < now.Count; i++)
        {
            if (i < list.Count && list[i] == now[i]) continue;
            list.Remove(now[i]); // it moved
            list.Insert(i, now[i]);
        }
    }

    /// <summary>The installation a screen shows after reading the list again: the one every screen shares
    /// (<see cref="AppSettings.LastInstallationId"/>, picked in the top bar), else the one it had, else the first.</summary>
    public static InstallationChoice? Pick(IEnumerable<InstallationChoice> choices, string? shared, string? current) =>
        choices.FirstOrDefault(c => c.Id == shared) ?? choices.FirstOrDefault(c => c.Id == current) ?? choices.FirstOrDefault();
}

/// <summary>The wall (2D) scan from one camera position: light patterns, capture, decode, place.</summary>
public static class QuickScan
{
    /// <summary>Captures one stop (<see cref="StopCaptureService"/>) and fills <see cref="Installation.Leds"/> with flat
    /// positions. The devices are switched off afterwards, also on failure or cancellation. The installation is changed
    /// only on success; saving it is the caller's job.</summary>
    /// <param name="capture">Hold, brightness and the other knobs of the capture.</param>
    /// <param name="dumpFolder">If set, the captured frames (PNG) and the decoder's statistics (stats.json) are saved there.</param>
    /// <returns>The stop; <c>Observations.ById.Count</c> is how many LEDs the camera identified.</returns>
    public static async Task<StopResult> ScanWallAsync(Installation inst, DeviceAccess access, ICameraSource camera, float wallWidth,
        StopCaptureService capture, Action<string>? progress = null, CancellationToken ct = default, string? dumpFolder = null)
    {
        if (inst.Leds.Count == 0) throw new InvalidOperationException("The installation has no LEDs. Add a device first.");
        if (!(wallWidth > 0)) throw new ArgumentException("The wall width must be above zero.");

        progress?.Invoke("Connecting…");
        var devices = await access.ConnectAllAsync(inst, ct);
        StopResult stop;
        try
        {
            stop = await capture.CaptureAsync(inst, devices, camera, progress, ct);
        }
        finally
        {
            foreach (var d in devices.Values) await d.DisposeAsync();
        }

        if (dumpFolder != null) await Task.Run(() => DumpStop(stop, dumpFolder), ct);
        var result = Reconstructor.Solve2D(stop.Observations, wallWidth);
        if (!result.Success)
            throw new InvalidOperationException($"No LED could be identified ({result.Error}) Check that the camera sees the lights, " +
                                                "the room is not too bright, and try a lower brightness or a longer hold time.");
        inst.Leds = LedAssessor.Assess([.. inst.Leds.Select(l => l.Ref)], result, ScanMode.Wall2D);
        inst.Mode = ScanMode.Wall2D;
        inst.Calibration = null;
        inst.NeedsRescan = false;
        float top = inst.Leds.Max(l => l.Position.Y);
        if (top > 0) inst.Height = top;
        return stop;
    }

    /// <summary>Sanity check of a scan: LEDs next to each other on the string should be next to each other in space.
    /// Looks at every pair of chain neighbors that were both measured.</summary>
    /// <returns>Pairs looked at, how many are farther apart than 3 × the median distance, and that median in meters.</returns>
    public static (int Pairs, int Outliers, float Median) ChainCheck(Installation inst)
    {
        var d = inst.Leds.Zip(inst.Leds.Skip(1))
            .Where(p => p.First.Status == LedStatus.Measured && p.Second.Status == LedStatus.Measured
                        && p.First.Ref.DeviceId == p.Second.Ref.DeviceId && p.Second.Ref.LocalIndex == p.First.Ref.LocalIndex + 1)
            .Select(p => System.Numerics.Vector3.Distance(p.First.Position, p.Second.Position)).Order().ToArray();
        if (d.Length == 0) return (0, 0, 0);
        float median = d[d.Length / 2];
        return (d.Length, d.Count(x => x > 3 * median), median);
    }

    /// <summary>Saves the captured frames (PNG) and the decoder's statistics (stats.json) of a stop: the first pass in
    /// the folder itself (what --decode reads), the others in pass2, pass3, …</summary>
    public static void DumpStop(StopResult stop, string folder)
    {
        for (int i = 0; i < stop.Passes.Count; i++)
            Dump(i == 0 ? folder : Path.Combine(folder, $"pass{i + 1}"), stop.Passes[i].Capture, stop.Passes[i].Diagnostics);
    }

    private static void Dump(string folder, StopCapture c, DecodeDiagnostics diagnostics)
    {
        Directory.CreateDirectory(folder);
        Png.Save(c.AllOnStart, Path.Combine(folder, "00-all-on.png"));
        Png.Save(c.AllOff, Path.Combine(folder, "01-all-off.png"));
        for (int i = 0; i < c.PatternFrames.Count; i++) Png.Save(c.PatternFrames[i], Path.Combine(folder, $"{i + 2:00}-pattern-{i}.png"));
        Png.Save(c.AllOnEnd, Path.Combine(folder, $"{c.PatternFrames.Count + 2:00}-all-on-end.png"));
        File.WriteAllText(Path.Combine(folder, "stats.json"), System.Text.Json.JsonSerializer.Serialize(diagnostics, new System.Text.Json.JsonSerializerOptions
        {
            IncludeFields = true, WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        }));
    }
}

/// <summary>Writes a <see cref="GrayImage"/> as an 8-bit grayscale PNG.</summary>
internal static class Png
{
    public static void Save(GrayImage image, string path)
    {
        using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        byte[] header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, image.Width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), image.Height);
        header[8] = 8; // bit depth; color type 0 = gray, no interlace
        Chunk(file, "IHDR", header);

        using var data = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(data, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            for (int y = 0; y < image.Height; y++)
            {
                z.WriteByte(0); // filter: none
                z.Write(image.Pixels, y * image.Width, image.Width);
            }
        Chunk(file, "IDAT", data.ToArray());
        Chunk(file, "IEND", []);
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> n = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(n, data.Length);
        s.Write(n);
        byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
        s.Write(body);
        uint crc = 0xFFFFFFFF;
        foreach (byte b in body)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(n, ~crc);
        s.Write(n);
    }
}
