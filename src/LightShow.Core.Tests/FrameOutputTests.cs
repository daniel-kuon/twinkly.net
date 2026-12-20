using System.Text.Json;
using LightShow.Core;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.Core.Tests;

public class FrameOutputTests
{
    private const int Pixels = 400;
    private static readonly FrameCostModel Model = new(BaseMs: 10, PerChangedLedMs: 0.1, SolidColorMs: 5, ModeSwitchMs: 30);
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    /// <summary>Not uniform, and every LED differs from every other step's frame.</summary>
    private static Rgb[] FullChange(int step) =>
        [.. Enumerable.Range(0, Pixels).Select(j => new Rgb((step + 1) / 100f, j % 2, 0f))];

    /// <summary>Like <see cref="FullChange"/>(0), with the first <paramref name="count"/> LEDs stepping.</summary>
    private static Rgb[] SmallChange(int step, int count)
    {
        var f = FullChange(0);
        for (int j = 0; j < count; j++) f[j] = new Rgb(0f, j % 2, (step + 1) / 100f);
        return f;
    }

    private static Rgb[] Uniform(Rgb c) => [.. Enumerable.Repeat(c, Pixels)];

    // ---- FrameCostModel ----

    [Fact]
    public void Fit_RecoversBaseAndPerChangedLed()
    {
        var truth = new FrameCostModel(12, 0.08, 0, 0);
        (int, double)[] samples = [.. new[] { 20, 100, 200, 400 }.Select(n => (n, 1000 / truth.FrameMs(n)))];

        var fit = FrameCostModel.Fit(samples, solidMaxGoodFps: 40, modeSwitchMs: 25);

        Assert.InRange(fit.BaseMs, 12 * 0.98, 12 * 1.02);
        Assert.InRange(fit.PerChangedLedMs, 0.08 * 0.98, 0.08 * 1.02);
        Assert.Equal(25, fit.SolidColorMs, 6);
        Assert.Equal(25, fit.ModeSwitchMs);
    }

    [Fact]
    public void Fit_ClampsToZero_AndHandlesFewSamples()
    {
        // Faster with more changes: a negative slope is not physical -> flat at the mean.
        var flat = FrameCostModel.Fit([(100, 20), (400, 40)], null);
        Assert.Equal(0, flat.PerChangedLedMs);
        Assert.Equal(37.5, flat.BaseMs, 6);
        Assert.Equal(0, flat.SolidColorMs);

        // A line that would cross below zero -> through the origin.
        var origin = FrameCostModel.Fit([(200, 100), (400, 25)], null);
        Assert.Equal(0, origin.BaseMs);
        Assert.Equal(0.09, origin.PerChangedLedMs, 6);

        Assert.Equal(new FrameCostModel(50, 0, 0, 0), FrameCostModel.Fit([(400, 20)], null));
        Assert.Equal(FrameCostModel.Unlimited, FrameCostModel.Fit([], null));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameCostModel.Fit([(400, 0)], null));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameCostModel.Fit([(400, double.NaN)], null));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameCostModel.Fit([], double.PositiveInfinity));
    }

    [Fact]
    public void DeviceInfo_TimingAndOutput_RoundTrip_AndOldJsonLoads()
    {
        var options = new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        var old = JsonSerializer.Deserialize<DeviceInfo>(
            """{"Id":"a","Driver":"twinkly","Address":"1.2.3.4","Name":"A","PixelCount":400,"Format":"Aww"}""", options)!;
        Assert.Null(old.Timing);
        Assert.Equal(OutputMode.Auto, old.Output);

        var d = old with { Timing = Model, Output = OutputMode.FramesOnly };
        Assert.Equal(d, JsonSerializer.Deserialize<DeviceInfo>(JsonSerializer.Serialize(d, options), options));
    }

    // ---- DeviceOutput ----

    [Fact]
    public async Task Limiter_FullChangeAt60Hz_SendsAbout20_DropsTheRest_EndsOnTheLastFrame()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.Auto, time); // 10 + 0.1 * 400 = 50 ms per frame

        for (int i = 0; i < 60; i++)
        {
            output.Submit(FullChange(i));
            time.Advance(TimeSpan.FromSeconds(1) / 60);
        }
        time.Advance(Ms(60)); // lets the last pending frame out

        Assert.InRange(output.FramesSent, 19, 22);
        Assert.Equal(60, output.FramesSent + output.FramesDropped);
        Assert.Equal(output.FramesSent, device.SentFrames.Count);
        Assert.Equal(FullChange(59), device.SentFrames[^1]);
        Assert.Equal(0, output.SolidColorSends);
    }

    [Fact]
    public async Task Limiter_SmallChanges_PassAtAHigherRate()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.Auto, time);
        output.Submit(FullChange(0));
        time.Advance(Ms(50));

        for (int i = 0; i < 60; i++) // 20 LEDs change: 10 + 0.1 * 20 = 12 ms per frame, under the 16.7 ms between submits
        {
            output.Submit(SmallChange(i, 20));
            time.Advance(TimeSpan.FromSeconds(1) / 60);
        }

        Assert.Equal(61, output.FramesSent);
        Assert.Equal(0, output.FramesDropped);
    }

    [Fact]
    public async Task Limiter_CountsChangesAgainstTheLastFrameSent_InEncodedBytes()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.Auto, time);
        output.Submit(FullChange(0));
        time.Advance(Ms(50));

        // Differs from the sent frame by less than one byte step: nothing to send.
        var same = FullChange(0);
        same[0] = same[0] with { R = same[0].R + 0.0001f };
        output.Submit(same);
        Assert.Equal(1, output.FramesSent);

        // 100 LEDs change -> the controller needs 20 ms for it, then takes the next frame.
        output.Submit(SmallChange(1, 100));
        Assert.Equal(2, output.FramesSent);
        output.Submit(FullChange(5));
        time.Advance(Ms(19));
        Assert.Equal(2, output.FramesSent);
        time.Advance(Ms(1));
        Assert.Equal(3, output.FramesSent);
    }

    [Fact]
    public async Task UniformFrames_UseTheSolidPath_AndSwitchingBackPaysTheModeSwitch()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.Auto, time);

        output.Submit(FullChange(0));              // t = 0: real-time frame, 50 ms
        time.Advance(Ms(50));
        output.Submit(Uniform(Rgb.White));         // t = 50: switch to solid, 30 + 5 ms
        output.Submit(Uniform(Rgb.Black));         // waits
        Assert.Equal([Rgb.White], device.SolidColors);
        time.Advance(Ms(34));
        Assert.Single(device.SolidColors);
        time.Advance(Ms(1));                       // t = 85: stays solid, 5 ms
        Assert.Equal([Rgb.White, Rgb.Black], device.SolidColors);
        time.Advance(Ms(5));
        output.Submit(Uniform(Rgb.White));         // t = 90: 5 ms
        Assert.Equal(3, output.SolidColorSends);
        Assert.Single(device.SentFrames);

        output.Submit(Uniform(Rgb.White));         // same color again: not resent
        time.Advance(Ms(5000));                    // and no keep-alive on the solid path
        Assert.Equal(3, output.SolidColorSends);

        output.Submit(FullChange(1));              // back to frames: 30 + 50 ms
        Assert.Equal(2, device.SentFrames.Count);
        output.Submit(FullChange(2));
        time.Advance(Ms(79));
        Assert.Equal(2, device.SentFrames.Count);
        time.Advance(Ms(1));
        Assert.Equal(3, device.SentFrames.Count);
        Assert.Equal(3, output.FramesSent);        // counts real-time frames only
    }

    [Fact]
    public async Task FramesOnly_NeverUsesTheSolidPath()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.FramesOnly, time);

        output.Submit(Uniform(Rgb.White));
        time.Advance(Ms(50));
        output.Submit(Uniform(Rgb.Black));

        Assert.Empty(device.SolidColors);
        Assert.Equal(0, output.SolidColorSends);
        Assert.Equal([Uniform(Rgb.White), Uniform(Rgb.Black)], device.SentFrames);
    }

    [Fact]
    public async Task UnchangedFrames_AreNotResent_ButKeptAliveEverySecond()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.Auto, time);

        for (int i = 0; i < 59; i++) // 0 .. 983 ms
        {
            output.Submit(FullChange(0));
            time.Advance(TimeSpan.FromSeconds(1) / 60);
        }
        Assert.Equal(1, output.FramesSent);
        Assert.Equal(0, output.FramesDropped);

        time.Advance(Ms(20)); // past 1 s, also without a new submit
        Assert.Equal(2, output.FramesSent);
        Assert.Equal(FullChange(0), device.SentFrames[1]);
        time.Advance(Ms(1000));
        time.Advance(Ms(1000));
        Assert.Equal(4, output.FramesSent);
    }

    private sealed class SlowDevice : ILightDevice
    {
        public TaskCompletionSource Gate = new();
        public List<Rgb[]> Sent { get; } = [];
        public bool Fail;
        public string Id => "slow";
        public string Name => "slow";
        public int PixelCount => 2;
        public ColorFormat ColorFormat => ColorFormat.Rgb;
        public DeviceCapabilities Capabilities { get; } = new(true, false, 0, 60);
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public async Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
        {
            Sent.Add(frame.ToArray());
            await Gate.Task.ConfigureAwait(false);
            if (Fail) throw new IOException("gone");
        }
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => Task.CompletedTask;
        public Task PlayMovieAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Sends_NeverOverlap_AndAFailedSendIsRetriedWithTheNextSubmit()
    {
        var device = new SlowDevice();
        await using var output = new DeviceOutput(device, FrameCostModel.Unlimited, OutputMode.Auto, new FakeTimeProvider());
        Rgb[] a = [Rgb.White, Rgb.Black], b = [Rgb.Black, Rgb.White], c = [Rgb.White, new(0.5f, 0, 0)];

        output.Submit(a);
        output.Submit(b); // the device is still busy with a
        output.Submit(c);
        Assert.Equal([a], device.Sent);

        var gate = device.Gate;
        device.Gate = new();
        gate.SetResult(); // a is done -> c goes out (b was replaced)
        Assert.Equal([a, c], device.Sent);
        Assert.Equal(1, output.FramesDropped);
        device.Fail = true;
        device.Gate.SetResult(); // c fails
        Assert.IsType<IOException>(output.LastError);

        device.Fail = false;
        output.Submit(c); // same frame, but the device never got it
        Assert.Equal([a, c, c], device.Sent);
        Assert.Null(output.LastError);
        Assert.Equal(2, output.FramesSent);

        Assert.Throws<ArgumentException>(() => output.Submit(new Rgb[3]));
    }

    // ---- FrameRouter ----

    [Fact]
    public async Task FrameRouter_LimitsEachDeviceByItsOwnModel()
    {
        var time = new FakeTimeProvider();
        var inst = Installation.CreateUnscanned([
            new DeviceInfo("a", "virtual", "", "A", 3, ColorFormat.Rgb, Timing: new FrameCostModel(100, 0, 0, 0), Output: OutputMode.FramesOnly),
            new DeviceInfo("b", "virtual", "", "B", 2, ColorFormat.Rgb)]);
        await using var a = new VirtualDevice("a", 3);
        await using var b = new VirtualDevice("b", 2);
        await using var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["a"] = a, ["b"] = b }, time);
        var ct = TestContext.Current.CancellationToken;

        for (int i = 0; i < 10; i++) // 10 frames in 90 ms; a is uniform, b is not
        {
            float v = (i + 1) / 10f;
            await router.SendAsync(new Rgb[] { new(v, 0, 0), new(v, 0, 0), new(v, 0, 0), new(v, 0, 0), new(0, v, 0) }, ct);
            if (i < 9) time.Advance(Ms(10));
        }

        Assert.Single(a.SentFrames);            // limited to one per 100 ms
        Assert.Empty(a.SolidColors);            // FramesOnly
        Assert.Equal(10, b.SentFrames.Count);   // no model: everything passes
        Assert.Equal(8, router.Outputs["a"].FramesDropped); // the ninth still waits
        Assert.Equal(10, router.Outputs["b"].FramesSent);

        time.Advance(Ms(10));
        Assert.Equal(new Rgb[] { new(1f, 0, 0), new(1f, 0, 0), new(1f, 0, 0) }, a.SentFrames[^1]);
    }

    // ---- FrameRateProbe ----

    private static int Changed(Rgb[] x, Rgb[] y, ColorFormat format)
    {
        int n = ColorEncoder.BytesPerLed(format);
        byte[] bx = new byte[x.Length * n], by = new byte[y.Length * n];
        ColorEncoder.Encode(x, format, bx);
        ColorEncoder.Encode(y, format, by);
        return Enumerable.Range(0, x.Length).Count(i => !bx.AsSpan(i * n, n).SequenceEqual(by.AsSpan(i * n, n)));
    }

    [Theory]
    [InlineData(400, 0.05, 20)]
    [InlineData(400, 0.25, 100)]
    [InlineData(400, 0.5, 200)]
    [InlineData(400, 1.0, 400)]
    [InlineData(250, 0.333, 83)]
    [InlineData(7, 0.5, 4)]
    [InlineData(400, 0.0, 0)]
    public void Probe_FrameSequence_ChangesExactlyTheRequestedLeds(int pixels, double fraction, int expected)
    {
        foreach (int seed in new[] { 1, 2, 12345 })
        {
            var frames = FrameRateProbe.FrameSequence(pixels, fraction, 30, seed);

            Assert.Equal(30, frames.Count);
            Assert.All(frames, f => Assert.Equal(pixels, f.Length));
            foreach (var format in Enum.GetValues<ColorFormat>())
                for (int i = 1; i < frames.Count; i++)
                    Assert.Equal(expected, Changed(frames[i - 1], frames[i], format));
            if (expected >= 2) // never uniform, so the limiter keeps it on the real-time path
                Assert.All(frames, f => Assert.Contains(f, c => c != f[0]));
        }
        Assert.Equal(FrameRateProbe.FrameSequence(pixels, fraction, 5, 9), FrameRateProbe.FrameSequence(pixels, fraction, 5, 9));
    }

    [Fact]
    public void Probe_SolidSequence_AlternatesWhiteAndBlack()
    {
        Assert.Equal([Rgb.White, Rgb.Black, Rgb.White, Rgb.Black, Rgb.White], FrameRateProbe.SolidSequence(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameRateProbe.FrameSequence(0, 0.5, 3, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameRateProbe.FrameSequence(10, 1.5, 3, 1));
    }
}
