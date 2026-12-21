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
        Assert.Equal("frameSamples", Assert.Throws<ArgumentOutOfRangeException>(() => FrameCostModel.Fit([(400, -1)], null)).ParamName);
        Assert.Equal("solidMaxGoodFps", Assert.Throws<ArgumentOutOfRangeException>(() => FrameCostModel.Fit([], double.PositiveInfinity)).ParamName);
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

    // Sends run on the thread pool: wait for them, so every assert sees a settled output.
    private static Task Put(DeviceOutput output, Rgb[] frame)
    {
        output.Submit(frame);
        return output.WhenIdleAsync();
    }

    private static Task Step(DeviceOutput output, FakeTimeProvider time, TimeSpan by)
    {
        time.Advance(by);
        return output.WhenIdleAsync();
    }

    [Fact]
    public async Task Limiter_FullChangeAt60Hz_SendsAbout20_DropsTheRest_EndsOnTheLastFrame()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.Auto, time); // 10 + 0.1 * 400 = 50 ms per frame

        for (int i = 0; i < 60; i++)
        {
            await Put(output, FullChange(i));
            await Step(output, time, TimeSpan.FromSeconds(1) / 60);
        }
        await Step(output, time, Ms(60)); // lets the last pending frame out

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
        await Put(output, FullChange(0));
        await Step(output, time, Ms(50));

        for (int i = 0; i < 60; i++) // 20 LEDs change: 10 + 0.1 * 20 = 12 ms per frame, under the 16.7 ms between submits
        {
            await Put(output, SmallChange(i, 20));
            await Step(output, time, TimeSpan.FromSeconds(1) / 60);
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
        await Put(output, FullChange(0));
        await Step(output, time, Ms(50));

        // Differs from the sent frame by less than one byte step: nothing to send.
        var same = FullChange(0);
        same[0] = same[0] with { R = same[0].R + 0.0001f };
        await Put(output, same);
        Assert.Equal(1, output.FramesSent);

        // 100 LEDs change -> the controller needs 20 ms for it, then takes the next frame.
        await Put(output, SmallChange(1, 100));
        Assert.Equal(2, output.FramesSent);
        await Put(output, FullChange(5));
        await Step(output, time, Ms(19));
        Assert.Equal(2, output.FramesSent);
        await Step(output, time, Ms(1));
        Assert.Equal(3, output.FramesSent);
    }

    [Fact]
    public async Task UniformFrames_UseTheSolidPath_AndSwitchingBackPaysTheModeSwitch()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.Auto, time);

        await Put(output, FullChange(0));              // t = 0: real-time frame, 50 ms
        await Step(output, time, Ms(50));
        await Put(output, Uniform(Rgb.White));         // t = 50: switch to solid, 30 + 5 ms
        await Put(output, Uniform(Rgb.Black));         // waits
        Assert.Equal([Rgb.White], device.SolidColors);
        await Step(output, time, Ms(34));
        Assert.Single(device.SolidColors);
        await Step(output, time, Ms(1));                       // t = 85: stays solid, 5 ms
        Assert.Equal([Rgb.White, Rgb.Black], device.SolidColors);
        await Step(output, time, Ms(5));
        await Put(output, Uniform(Rgb.White));         // t = 90: 5 ms
        Assert.Equal(3, output.SolidColorSends);
        Assert.Single(device.SentFrames);

        await Put(output, Uniform(Rgb.White));         // same color again: not resent
        await Step(output, time, Ms(5000));                    // and no keep-alive on the solid path
        Assert.Equal(3, output.SolidColorSends);

        await Put(output, FullChange(1));              // back to frames: 30 + 50 ms
        Assert.Equal(2, device.SentFrames.Count);
        await Put(output, FullChange(2));
        await Step(output, time, Ms(79));
        Assert.Equal(2, device.SentFrames.Count);
        await Step(output, time, Ms(1));
        Assert.Equal(3, device.SentFrames.Count);
        Assert.Equal(3, output.FramesSent);        // counts real-time frames only
    }

    [Fact]
    public async Task FramesOnly_NeverUsesTheSolidPath()
    {
        var time = new FakeTimeProvider();
        await using var device = new VirtualDevice("a", Pixels);
        await using var output = new DeviceOutput(device, Model, OutputMode.FramesOnly, time);

        await Put(output, Uniform(Rgb.White));
        await Step(output, time, Ms(50));
        await Put(output, Uniform(Rgb.Black));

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
            await Put(output, FullChange(0));
            await Step(output, time, TimeSpan.FromSeconds(1) / 60);
        }
        Assert.Equal(1, output.FramesSent);
        Assert.Equal(0, output.FramesDropped);

        await Step(output, time, Ms(20)); // past 1 s, also without a new submit
        Assert.Equal(2, output.FramesSent);
        Assert.Equal(FullChange(0), device.SentFrames[1]);
        await Step(output, time, Ms(1000));
        await Step(output, time, Ms(1000));
        Assert.Equal(4, output.FramesSent);
    }

    /// <summary>Error events come on their own thread-pool thread: wait (real time) until they are in.</summary>
    private static async Task Eventually(Func<bool> condition)
    {
        for (int i = 0; i < 5000 && !condition(); i++)
            await Task.Delay(1, TestContext.Current.CancellationToken);
        Assert.True(condition());
    }

    private sealed class SlowDevice : ILightDevice
    {
        public TaskCompletionSource Gate = new();
        public SemaphoreSlim Started { get; } = new(0);
        public List<Rgb[]> Sent { get; } = [];
        public bool Fail;
        public bool IsOff;
        public CancellationToken LastToken;
        public string Id => "slow";
        public string Name => "slow";
        public int PixelCount => 2;
        public ColorFormat ColorFormat => ColorFormat.Rgb;
        public DeviceCapabilities Capabilities { get; } = new(true, false, 0, 60);
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public async Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
        {
            Sent.Add(frame.ToArray());
            LastToken = ct;
            Started.Release();
            await Gate.Task.ConfigureAwait(false);
            if (Fail) throw new IOException("gone");
        }
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => Task.CompletedTask;
        public Task PlayMovieAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(CancellationToken ct = default) { IsOff = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Sends_NeverOverlap_AndRunOffTheCallersThread()
    {
        var ct = TestContext.Current.CancellationToken;
        var device = new SlowDevice();
        await using var output = new DeviceOutput(device, FrameCostModel.Unlimited, OutputMode.Auto, new FakeTimeProvider());
        Rgb[] a = [Rgb.White, Rgb.Black], b = [Rgb.Black, Rgb.White], c = [Rgb.White, new(0.5f, 0, 0)];

        output.Submit(a); // returns although the device does not
        await device.Started.WaitAsync(ct);
        output.Submit(b); // the device is still busy with a
        output.Submit(c);
        Assert.Equal([a], device.Sent);

        var gate = device.Gate;
        device.Gate = new();
        gate.SetResult(); // a is done -> c goes out (b was replaced)
        await device.Started.WaitAsync(ct);
        Assert.Equal([a, c], device.Sent);
        Assert.Equal(1, output.FramesDropped);
        device.Gate.SetResult();
        await output.WhenIdleAsync();
        Assert.Equal(2, output.FramesSent);

        Assert.Throws<ArgumentException>(() => output.Submit(new Rgb[3]));
    }

    [Fact]
    public async Task FailedSend_RaisesErrorOnce_AndIsRetriedWithBackoff_WithoutANewSubmit()
    {
        var time = new FakeTimeProvider();
        var device = new SlowDevice { Fail = true };
        device.Gate.SetResult();
        await using var output = new DeviceOutput(device, FrameCostModel.Unlimited, OutputMode.Auto, time);
        var errors = new List<(string Id, Exception E)>();
        output.Error += (id, e) => { lock (errors) errors.Add((id, e)); };
        Rgb[] a = [Rgb.White, Rgb.Black];

        await Put(output, a);                       // fails; retry in 100 ms
        Assert.Single(device.Sent);
        await Eventually(() => { lock (errors) return errors.Count == 1; });
        Assert.Equal("slow", Assert.Single(errors).Id);
        Assert.IsType<IOException>(errors[0].E);
        Assert.IsType<IOException>(output.LastError);

        await Step(output, time, Ms(99));
        Assert.Single(device.Sent);
        await Step(output, time, Ms(1));            // fails again; retry in 200 ms
        Assert.Equal(2, device.Sent.Count);
        await Eventually(() => { lock (errors) return errors.Count == 2; });
        await Step(output, time, Ms(199));
        Assert.Equal(2, device.Sent.Count);

        device.Fail = false;
        await Step(output, time, Ms(1));            // the stranded frame arrives
        Assert.Equal([a, a, a], device.Sent);
        Assert.Equal(1, output.FramesSent);
        Assert.Null(output.LastError);
        Assert.Equal(2, output.ErrorCount);         // sticky
        Assert.Equal(2, errors.Count);

        await Step(output, time, Ms(1000));         // and the keep-alive runs again
        Assert.Equal(2, output.FramesSent);

        device.Fail = true;                         // backoff starts over, doubles up to 2 s
        await Step(output, time, Ms(1000));
        foreach (int ms in new[] { 100, 200, 400, 800, 1600, 2000, 2000 })
            await Step(output, time, Ms(ms));
        Assert.Equal(2 + 8, output.ErrorCount);
        await Eventually(() => { lock (errors) return errors.Count == 2 + 8; });
    }

    [Fact]
    public async Task Error_HandlerThatBlocksOrThrows_DoesNotHoldUpTheOutput()
    {
        var time = new FakeTimeProvider();
        var device = new SlowDevice { Fail = true };
        device.Gate.SetResult();
        await using var output = new DeviceOutput(device, FrameCostModel.Unlimited, OutputMode.Auto, time);
        using var release = new ManualResetEventSlim();
        output.Error += (_, _) => { release.Wait(); throw new InvalidOperationException("listener bug"); };

        await Put(output, [Rgb.White, Rgb.Black]); // the handler is stuck, the output is not
        device.Fail = false;
        await Step(output, time, Ms(100));

        Assert.Equal(1, output.FramesSent);
        release.Set();
    }

    [Fact]
    public async Task Dispose_WithAHungSend_CancelsItAfterTheGrace_AndIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var device = new SlowDevice(); // its gate never opens
        var output = new DeviceOutput(device, FrameCostModel.Unlimited, OutputMode.Auto, time);
        int errors = 0;
        output.Error += (_, _) => Interlocked.Increment(ref errors);
        output.Submit([Rgb.White, Rgb.Black]);
        await device.Started.WaitAsync(ct);

        var dispose = output.DisposeAsync().AsTask();
        Assert.True(output.DisposeAsync().IsCompleted); // the second call does not wait
        time.Advance(DeviceOutput.StopGrace - Ms(1));
        await Task.Delay(50, ct);
        Assert.False(dispose.IsCompleted);
        Assert.False(device.LastToken.IsCancellationRequested);

        time.Advance(Ms(1));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(device.LastToken.IsCancellationRequested);

        device.Fail = true;
        device.Gate.SetResult(); // the abandoned send ends late and badly: nobody is told, nothing is retried
        await output.WhenIdleAsync();
        await Task.Delay(50, ct);
        Assert.Equal(0, Volatile.Read(ref errors));
        Assert.Single(device.Sent);
    }

    [Fact]
    public async Task Submit_AfterDispose_IsIgnored()
    {
        await using var device = new VirtualDevice("a", 2);
        var output = new DeviceOutput(device, FrameCostModel.Unlimited, OutputMode.Auto, new FakeTimeProvider());
        await output.DisposeAsync();

        output.Submit([Rgb.White, Rgb.Black]);
        await output.WhenIdleAsync();
        await output.DisposeAsync();

        Assert.Empty(device.SentFrames);
    }

    // ---- FrameRouter ----

    private static Task Idle(FrameRouter router) => Task.WhenAll(router.Outputs.Values.Select(o => o.WhenIdleAsync()));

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
            await Idle(router);
            if (i < 9) time.Advance(Ms(10));
            await Idle(router);
        }

        Assert.Single(a.SentFrames);            // limited to one per 100 ms
        Assert.Empty(a.SolidColors);            // FramesOnly
        Assert.Equal(10, b.SentFrames.Count);   // no model: everything passes
        Assert.Equal(8, router.Outputs["a"].FramesDropped); // the ninth still waits
        Assert.Equal(10, router.Outputs["b"].FramesSent);

        time.Advance(Ms(10));
        await Idle(router);
        Assert.Equal(new Rgb[] { new(1f, 0, 0), new(1f, 0, 0), new(1f, 0, 0) }, a.SentFrames[^1]);
    }

    [Fact]
    public async Task FrameRouter_Stop_SendsNothingMore_AndTurnsDevicesOff()
    {
        var time = new FakeTimeProvider();
        var ct = TestContext.Current.CancellationToken;
        var inst = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "", "A", 2, ColorFormat.Rgb, Timing: new FrameCostModel(100, 0, 0, 0))]);
        await using var a = new VirtualDevice("a", 2);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["a"] = a }, time);

        await router.SendAsync(new Rgb[] { Rgb.White, Rgb.Black }, ct);
        await Idle(router);
        await router.SendAsync(new Rgb[] { Rgb.Black, Rgb.White }, ct); // waits for its turn
        Assert.False(a.IsOff);

        await router.StopAsync();
        Assert.True(a.IsOff);

        time.Advance(Ms(5000));                                         // neither the waiting frame nor a keep-alive
        await router.SendAsync(new Rgb[] { Rgb.White, Rgb.White }, ct); // ignored, does not throw
        Assert.True(router.SendAsync(new Rgb[1], ct).IsFaulted);        // wrong length: a faulted task, not a throw
        await Idle(router);
        Assert.Single(a.SentFrames);
        Assert.Empty(a.SolidColors);
        Assert.True(a.IsOff);

        await router.DisposeAsync(); // stopping twice is fine
    }

    [Fact]
    public async Task FrameRouter_Stop_WithoutTurnOff_AndErrorEvent()
    {
        var device = new SlowDevice { Fail = true };
        device.Gate.SetResult();
        var inst = Installation.CreateUnscanned([new DeviceInfo("slow", "virtual", "", "S", 2, ColorFormat.Rgb)]);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["slow"] = device }, new FakeTimeProvider());
        var errors = new List<string>();
        router.Error += (id, e) => { lock (errors) errors.Add($"{id}: {e.Message}"); };

        await router.SendAsync(new Rgb[] { Rgb.White, Rgb.Black }, TestContext.Current.CancellationToken);
        await Idle(router);
        await Eventually(() => { lock (errors) return errors.Count == 1; });
        Assert.Equal(["slow: gone"], errors);
        Assert.Equal(1, router.Outputs["slow"].ErrorCount);

        await router.StopAsync(turnOff: false);
        Assert.False(device.IsOff);
    }

    [Fact]
    public async Task FrameRouter_Stop_WithAHungSend_ReturnsAfterTheGrace_AndStillTurnsOff()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var device = new SlowDevice(); // its gate never opens
        var inst = Installation.CreateUnscanned([new DeviceInfo("slow", "virtual", "", "S", 2, ColorFormat.Rgb)]);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["slow"] = device }, time);
        await router.SendAsync(new Rgb[] { Rgb.White, Rgb.Black }, ct);
        await device.Started.WaitAsync(ct);

        var stop = router.StopAsync();
        await Task.Delay(50, ct);
        Assert.False(stop.IsCompleted);
        Assert.False(device.IsOff);

        time.Advance(DeviceOutput.StopGrace);
        await stop.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(device.LastToken.IsCancellationRequested);
        Assert.True(device.IsOff);
        Assert.Single(device.Sent);
    }

    private sealed class NeverOff(string id) : ILightDevice
    {
        public string Id => id;
        public string Name => id;
        public int PixelCount => 1;
        public ColorFormat ColorFormat => ColorFormat.Rgb;
        public DeviceCapabilities Capabilities { get; } = new(true, false, 0, 60);
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => Task.CompletedTask;
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => Task.CompletedTask;
        public Task PlayMovieAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(CancellationToken ct = default) => new TaskCompletionSource().Task; // ignores the token too
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FrameRouter_Stop_WithADeviceThatNeverTurnsOff_TimesOut()
    {
        var time = new FakeTimeProvider();
        var device = new NeverOff("n");
        var inst = Installation.CreateUnscanned([new DeviceInfo("n", "virtual", "", "N", 1, ColorFormat.Rgb)]);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["n"] = device }, time);

        var stop = router.StopAsync();
        for (int i = 0; i < 5000 && !stop.IsCompleted; i++) // the outputs stop on their own threads first
        {
            time.Advance(DeviceOutput.StopGrace);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<TimeoutException>(() => stop);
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

            // White/off only: the changing LEDs are white in the even frames, everything is off in the odd ones.
            for (int i = 0; i < frames.Count; i++)
                Assert.Equal(i % 2 == 0 ? expected : 0, frames[i].Count(c => c == Rgb.White));
            Assert.All(frames, f => Assert.All(f, c => Assert.True(c == Rgb.White || c == Rgb.Black)));

            // Spread evenly over the string (around its end too), not one block.
            var lit = Enumerable.Range(0, pixels).Where(i => frames[0][i] == Rgb.White).ToList();
            var gaps = lit.Select((p, k) => (lit[(k + 1) % lit.Count] - p + pixels - 1) % pixels + 1).ToList();
            if (lit.Count > 0) Assert.InRange(gaps.Max() - gaps.Min(), 0, 1);
        }
        Assert.Equal(FrameRateProbe.FrameSequence(pixels, fraction, 5, 9), FrameRateProbe.FrameSequence(pixels, fraction, 5, 9));
    }

    [Fact]
    public void Probe_WhiteIsFullOnTheWireInEveryColorFormat()
    {
        byte[] Bytes(ColorFormat f)
        {
            var b = new byte[ColorEncoder.BytesPerLed(f)];
            ColorEncoder.Encode([Rgb.White], f, b);
            return b;
        }

        Assert.Equal([255, 255, 255], Bytes(ColorFormat.Rgb));
        Assert.Equal([255, 0, 0, 0], Bytes(ColorFormat.Rgbw)); // the white channel alone
        Assert.Equal([0, 128, 128], Bytes(ColorFormat.Aww)); // no amber; warm and cold share the white
    }

    [Fact]
    public void Probe_SolidSequence_AlternatesWhiteAndBlack()
    {
        Assert.Equal([Rgb.White, Rgb.Black, Rgb.White, Rgb.Black, Rgb.White], FrameRateProbe.SolidSequence(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameRateProbe.FrameSequence(0, 0.5, 3, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameRateProbe.FrameSequence(10, 1.5, 3, 1));
    }
}
