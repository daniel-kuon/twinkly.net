using LightShow.Core;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.Core.Tests;

public class FrameRouterTests
{
    [Fact]
    public async Task FrameRouter_SplitsByDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        var inst = Installation.CreateUnscanned([
            new DeviceInfo("a", "virtual", "", "A", 3, ColorFormat.Rgb),
            new DeviceInfo("b", "virtual", "", "B", 2, ColorFormat.Rgb)]);
        await using var a = new VirtualDevice("a", 3);
        await using var b = new VirtualDevice("b", 2);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["a"] = a, ["b"] = b });
        Rgb[] c = [new(0.1f, 0, 0), new(0.2f, 0, 0), new(0.3f, 0, 0), new(0.4f, 0, 0), new(0.5f, 0, 0)];

        await router.SendAsync(c, ct);
        await Task.WhenAll(router.Outputs.Values.Select(o => o.WhenIdleAsync()));
        Assert.Equal([c[0], c[1], c[2]], Assert.Single(a.SentFrames));
        Assert.Equal([c[3], c[4]], Assert.Single(b.SentFrames));

        // interleaved Leds: a2, b1, a0, b0, a1 -> devices still receive LocalIndex order
        int[] order = [2, 4, 0, 3, 1];
        var leds = inst.Leds.ToArray();
        inst.Leds = [.. order.Select(i => leds[i])];
        router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["a"] = a, ["b"] = b });

        await router.SendAsync(c, ct);
        await Task.WhenAll(router.Outputs.Values.Select(o => o.WhenIdleAsync()));
        Assert.Equal([c[2], c[4], c[0]], a.SentFrames[1]);
        Assert.Equal([c[3], c[1]], b.SentFrames[1]);
    }

    [Fact]
    public async Task FrameRouter_RejectsWrongFrameLength()
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "", "A", 3, ColorFormat.Rgb)]);
        await using var a = new VirtualDevice("a", 3);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["a"] = a });
        await Assert.ThrowsAsync<ArgumentException>(() => router.SendAsync(new Rgb[2], TestContext.Current.CancellationToken));
    }

    /// <summary>Its send hangs until <see cref="Gate"/> opens and ignores the token.</summary>
    private sealed class HungDevice(string id) : ILightDevice
    {
        public TaskCompletionSource Gate { get; } = new();
        public SemaphoreSlim Started { get; } = new(0);
        public int InFlight, SetOffCalls, InFlightAtOff;
        public string Id => id;
        public string Name => id;
        public int PixelCount => 1;
        public ColorFormat ColorFormat => ColorFormat.Rgb;
        public DeviceCapabilities Capabilities { get; } = new(true, false, 0, 60);
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public async Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
        {
            Interlocked.Increment(ref InFlight);
            Started.Release();
            await Gate.Task.ConfigureAwait(false);
            Interlocked.Decrement(ref InFlight);
        }
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default) => Task.CompletedTask;
        public Task PlayMovieAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOffAsync(CancellationToken ct = default)
        {
            InFlightAtOff += Volatile.Read(ref InFlight);
            SetOffCalls++;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Stop_waits_out_a_hung_send_and_does_not_switch_that_device_off_over_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var hung = new HungDevice("hung");
        await using var ok = new VirtualDevice("ok", 1);
        var inst = Installation.CreateUnscanned([
            new DeviceInfo("hung", "virtual", "", "H", 1, ColorFormat.Rgb),
            new DeviceInfo("ok", "virtual", "", "O", 1, ColorFormat.Rgb)]);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["hung"] = hung, ["ok"] = ok }, time);
        await router.SendAsync(new Rgb[] { Rgb.White, new(0.5f, 0, 0) }, ct);
        await hung.Started.WaitAsync(ct);
        await router.Outputs["ok"].WhenIdleAsync();
        Assert.False(ok.IsOff);

        var stop = router.StopAsync();
        time.Advance(DeviceOutput.StopGrace); // the wait for the send: it is cancelled now
        await Task.Delay(50, ct);
        Assert.False(stop.IsCompleted);       // and given as long again to end
        Assert.False(ok.IsOff);
        for (int i = 0; i < 5000 && !stop.IsCompleted; i++) // the second wait starts on a thread of its own
        {
            time.Advance(DeviceOutput.StopGrace);
            await Task.Delay(1, ct);
        }

        var e = await Assert.ThrowsAsync<TimeoutException>(() => stop);
        Assert.Equal("'hung' did not stop sending in time; its lights may still be on.", e.Message);
        Assert.Equal(0, hung.SetOffCalls);
        Assert.Equal(0, hung.InFlightAtOff);
        Assert.True(ok.IsOff);
        Assert.True(router.Outputs["hung"].Abandoned);
        Assert.False(router.Outputs["ok"].Abandoned);
        hung.Gate.SetResult();
    }

    private sealed class OffFails(string id) : ILightDevice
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
        public Task SetOffAsync(CancellationToken ct = default) => Task.FromException(new IOException("no answer"));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Stop_names_the_hung_device_also_when_switching_another_one_off_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var hung = new HungDevice("hung");
        var inst = Installation.CreateUnscanned([
            new DeviceInfo("hung", "virtual", "", "H", 1, ColorFormat.Rgb),
            new DeviceInfo("bad", "virtual", "", "B", 1, ColorFormat.Rgb)]);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["hung"] = hung, ["bad"] = new OffFails("bad") }, time);
        await router.SendAsync(new Rgb[] { Rgb.White, Rgb.White }, ct);
        await hung.Started.WaitAsync(ct);

        var stop = router.StopAsync();
        for (int i = 0; i < 5000 && !stop.IsCompleted; i++)
        {
            time.Advance(DeviceOutput.StopGrace);
            await Task.Delay(1, ct);
        }

        var e = await Assert.ThrowsAsync<TimeoutException>(() => stop);
        Assert.Equal("'hung' did not stop sending in time; its lights may still be on. Switching the other lights off failed: no answer", e.Message);
        Assert.IsType<IOException>(e.InnerException);
        Assert.Equal(0, hung.SetOffCalls);
        hung.Gate.SetResult();
    }

    [Fact]
    public async Task Stop_switches_off_a_device_whose_send_ends_once_it_is_cancelled()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var slow = new HungDevice("slow");
        var inst = Installation.CreateUnscanned([new DeviceInfo("slow", "virtual", "", "S", 1, ColorFormat.Rgb)]);
        var router = new FrameRouter(inst, new Dictionary<string, ILightDevice> { ["slow"] = slow }, time);
        await router.SendAsync(new Rgb[] { Rgb.White }, ct);
        await slow.Started.WaitAsync(ct);

        var stop = router.StopAsync();
        time.Advance(DeviceOutput.StopGrace);
        await Task.Delay(50, ct);
        Assert.Equal(0, slow.SetOffCalls); // not while the send runs
        slow.Gate.SetResult();             // the send ends within the second wait
        await stop.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(1, slow.SetOffCalls);
        Assert.Equal(0, slow.InFlightAtOff);
        Assert.False(router.Outputs["slow"].Abandoned);
    }
}
