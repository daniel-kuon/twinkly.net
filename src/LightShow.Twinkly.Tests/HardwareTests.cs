using System.Diagnostics;
using LightShow.Core;

namespace LightShow.Twinkly.Tests;

/// <summary>Talk to a real device. Skipped unless LIGHTSHOW_TWINKLY_IP is set. Every test leaves the device off.</summary>
public class HardwareTests
{
    private static readonly string? Ip = Environment.GetEnvironmentVariable("LIGHTSHOW_TWINKLY_IP");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<TwinklyDevice> ConnectAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Ip), "LIGHTSHOW_TWINKLY_IP is not set.");
        var device = new TwinklyDevice(Ip!, new HttpClient { Timeout = TimeSpan.FromSeconds(5) });
        await device.ConnectAsync(Ct);
        return device;
    }

    private static void Log(string message) => TestContext.Current.TestOutputHelper?.WriteLine(message);

    [Fact]
    public async Task Hardware_Connect()
    {
        await using var device = await ConnectAsync();
        try
        {
            Log($"{device.Name} id={device.Id} pixels={device.PixelCount} format={device.ColorFormat} {device.Capabilities}");
            Assert.Matches("^([0-9a-f]{2}:){5}[0-9a-f]{2}$", device.Id);
            Assert.True(device.PixelCount > 0);
            Assert.True(device.Capabilities.MovieCapacityFrames > 0);
        }
        finally
        {
            await device.SetOffAsync(CancellationToken.None); // also after a failure or cancellation
        }
    }

    [Fact]
    public async Task Hardware_SendFrames()
    {
        await using var device = await ConnectAsync();
        try
        {
            device.MinFrameInterval = TimeSpan.FromMilliseconds(100);
            var red = Enumerable.Repeat(new Rgb(1f, 0f, 0f), device.PixelCount).ToArray();
            var white = Enumerable.Repeat(Rgb.White, device.PixelCount).ToArray();

            var clock = Stopwatch.StartNew();
            int sent = 0;
            while (clock.Elapsed < TimeSpan.FromSeconds(2))
                await device.SendFrameAsync(((sent++ / 5) & 1) == 0 ? red : white, Ct); // swap every 0.5 s

            Log($"Sent {sent} frames in {clock.ElapsedMilliseconds} ms, alternating red/white every 0.5 s.");
            Assert.InRange(sent, 15, 22); // MinFrameInterval paces the loop to ~10 fps
        }
        finally
        {
            await device.SetOffAsync(CancellationToken.None); // also after a failure or cancellation
        }
    }

    /// <summary>
    /// Lights the string, so it needs someone watching: runs only with LIGHTSHOW_TWINKLY_VISUAL=1 on top of the IP.
    /// Expect one second of white/black flashes (solid-color path), then one second of three-color blocks on a
    /// quarter of the string, limited by a guessed cost model.
    /// </summary>
    [Fact]
    public async Task Hardware_Visual_SolidColorAndLimitedFrames()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LIGHTSHOW_TWINKLY_VISUAL") == "1", "LIGHTSHOW_TWINKLY_VISUAL is not 1.");
        await using var device = await ConnectAsync();
        try
        {
            var output = new DeviceOutput(device, new FrameCostModel(BaseMs: 20, PerChangedLedMs: 0.1, SolidColorMs: 50, ModeSwitchMs: 100), OutputMode.Auto);
            await using (output)
            {
                foreach (var color in FrameRateProbe.SolidSequence(10))
                {
                    output.Submit(Enumerable.Repeat(color, device.PixelCount).ToArray());
                    await Task.Delay(100, Ct);
                }
                foreach (var frame in FrameRateProbe.FrameSequence(device.PixelCount, 0.25, 60, seed: 1))
                {
                    output.Submit(frame);
                    await Task.Delay(1000 / 60, Ct);
                }
            }
            Log($"solid sends {output.SolidColorSends}, frames sent {output.FramesSent}, dropped {output.FramesDropped}, error {output.LastError?.Message}");
            Assert.Null(output.LastError);
            Assert.True(output.SolidColorSends > 0 && output.FramesSent > 0);
        }
        finally
        {
            await device.SetOffAsync(CancellationToken.None); // also after a failure or cancellation
        }
    }

    [Fact]
    public async Task Hardware_Discovery_FindsDevice()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Ip), "LIGHTSHOW_TWINKLY_IP is not set.");

        var found = new List<DiscoveredDevice>();
        await foreach (var d in new TwinklyDiscovery().DiscoverAsync(TimeSpan.FromSeconds(3), Ct))
        {
            Log(d.ToString());
            found.Add(d);
            if (d.Address == Ip) break;
        }

        Assert.Contains(found, d => d.Address == Ip && d.Driver == "twinkly");
    }

    /// <summary>
    /// Lights one wire byte at a time so a human can tell which physical channel it drives. Compare what was seen
    /// with the logged assumption and correct <see cref="ColorEncoder.AwwOrder"/> if they differ.
    /// </summary>
    [Fact]
    public async Task Hardware_AwwChannelProbe()
    {
        await using var device = await ConnectAsync();
        try
        {
            int n = ColorEncoder.BytesPerLed(device.ColorFormat);
            var frame = new byte[device.PixelCount * n];

            for (int channel = 0; channel < 3; channel++)
            {
                Array.Clear(frame);
                for (int i = channel; i < frame.Length; i += n)
                    frame[i] = 255;

                string assumed = device.ColorFormat == ColorFormat.Aww ? ColorEncoder.AwwOrder[channel].ToString() : $"{device.ColorFormat} byte {channel}";
                Log($"{DateTime.Now:HH:mm:ss.fff} step {channel + 1}/3: byte{channel}=255, other bytes 0, for 1.5 s. Currently assumed to be: {assumed}");

                var clock = Stopwatch.StartNew();
                while (clock.Elapsed < TimeSpan.FromSeconds(1.5))
                {
                    await device.SendRawFrameAsync(frame, Ct);
                    await Task.Delay(100, Ct);
                }
            }

        }
        finally
        {
            await device.SetOffAsync(CancellationToken.None); // also after a failure or cancellation
        }
    }
}
