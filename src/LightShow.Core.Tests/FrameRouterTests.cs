using LightShow.Core;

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
}
