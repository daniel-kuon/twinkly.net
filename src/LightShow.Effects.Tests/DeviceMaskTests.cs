using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class DeviceMaskTests
{
    /// <summary>Devices one after the other on a vertical line, 10 cm between LEDs.</summary>
    private static Installation Install(params VirtualDevice[] devices)
    {
        var inst = Installation.CreateUnscanned(
            devices.Select(d => new DeviceInfo(d.Id, "virtual", "", d.Name, d.PixelCount, d.ColorFormat)));
        for (int i = 0; i < inst.Leds.Count; i++) inst.Leds[i].Position = new Vector3(0, i * 0.1f, 0);
        return inst;
    }

    private static Installation RgbAndAww() => Install(new VirtualDevice("a", 4), new VirtualDevice("b", 4, ColorFormat.Aww));

    /// <summary>White Solid limited by <paramref name="mask"/>; returns the indices of the lit LEDs.</summary>
    private static int[] Lit(Installation inst, Mask mask)
    {
        var c = new EffectContext { Geometry = LedGeometry.From(inst) };
        var output = new Rgb[c.Geometry.Count];
        Compositor.Compose([(new Layer { Content = Kit.Solid(Rgb.White), Mask = mask }, 0.0)], c, output);
        Assert.All(output, px => Assert.True(px == Rgb.White || px == Rgb.Black));
        return [.. Enumerable.Range(0, output.Length).Where(i => output[i] == Rgb.White)];
    }

    [Fact]
    public void DeviceSetMask_OnlySelectedDevice()
    {
        Assert.Equal([4, 5, 6, 7], Lit(RgbAndAww(), new DeviceSetMask(["b"])));
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Lit(RgbAndAww(), new DeviceSetMask(["b", "a"])));
        Assert.Empty(Lit(RgbAndAww(), new DeviceSetMask([])));
    }

    [Fact]
    public void CapabilityMask_WhiteOnlyOnWhiteDevices()
    {
        var inst = Install(new VirtualDevice("rgb", 2), new VirtualDevice("aww", 2, ColorFormat.Aww), new VirtualDevice("rgbw", 2, ColorFormat.Rgbw));
        inst.Leds.Add(new Led { Ref = new LedRef("gone", 0), Position = new Vector3(0, 0.6f, 0) }); // device not listed: counts as Rgb

        Assert.Equal([ColorFormat.Rgb, ColorFormat.Rgb, ColorFormat.Aww, ColorFormat.Aww, ColorFormat.Rgbw, ColorFormat.Rgbw, ColorFormat.Rgb],
            LedGeometry.From(inst).Format);
        Assert.Equal([2, 3, 4, 5], Lit(inst, new DeviceCapabilityMask(DeviceCapability.WhiteChannel)));
        Assert.Equal([0, 1, 4, 5, 6], Lit(inst, new DeviceCapabilityMask(DeviceCapability.FullColor)));
        Assert.Equal([4, 5], Lit(inst, new DeviceCapabilityMask(DeviceCapability.WhiteChannel | DeviceCapability.FullColor)));
        Assert.Equal([0, 1, 2, 3, 4, 5, 6], Lit(inst, new DeviceCapabilityMask(DeviceCapability.None)));
    }

    [Fact]
    public void DeviceGroupMask_UnknownGroup_LightsNothing()
    {
        var inst = RgbAndAww();
        inst.DeviceGroups["warm"] = ["b", "not here"];

        Assert.Equal([4, 5, 6, 7], Lit(inst, new DeviceGroupMask("warm")));
        Assert.Empty(Lit(inst, new DeviceGroupMask("no such group")));

        var g = LedGeometry.From(inst);
        inst.DeviceGroups["warm"].Add("a"); // the geometry keeps its own copy
        Assert.Equal(["b", "not here"], g.DeviceGroups["warm"]);
    }

    [Fact]
    public void AllMask_CombinesSliceAndDevice()
    {
        var upperHalf = new HeightBandMask(0.4f, 1f); // LEDs 3..7 of 8
        Assert.Equal([3], Lit(RgbAndAww(), new AllMask([upperHalf, new DeviceSetMask(["a"])])));
        Assert.Equal([4, 5, 6, 7], Lit(RgbAndAww(), new AllMask([upperHalf, new DeviceCapabilityMask(DeviceCapability.WhiteChannel)])));
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Lit(RgbAndAww(), new AllMask([])));
    }

    [Fact]
    public void Masks_JsonRoundTrip()
    {
        Mask[] masks =
        [
            new DeviceSetMask(["a", "b"]), new DeviceCapabilityMask(DeviceCapability.WhiteChannel | DeviceCapability.FullColor),
            new DeviceGroupMask("left side"),
            new AllMask([new HeightBandMask(0.5f, 1f), new DeviceSetMask(["b"]), new AllMask([new DeviceGroupMask("g")])]),
        ];
        foreach (var mask in masks)
        {
            // Compared as JSON: records holding lists compare those by reference.
            string json = JsonSerializer.Serialize(mask, EffectJson.Options);
            var back = JsonSerializer.Deserialize<Mask>(json, EffectJson.Options)!;
            Assert.IsType(mask.GetType(), back);
            Assert.Equal(json, JsonSerializer.Serialize(back, EffectJson.Options));
        }
        Assert.Equal(["a", "b"], JsonSerializer.Deserialize<Mask>(
            JsonSerializer.Serialize<Mask>(masks[0], EffectJson.Options), EffectJson.Options) is DeviceSetMask m ? m.DeviceIds : null);
    }

    [Fact]
    public void Show_PlaysOnOtherInstallation()
    {
        var timeline = Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White))));
        timeline.Tracks[0].Mask = new AllMask([new DeviceSetMask(["tree"]), new DeviceGroupMask("left side")]);
        var show = new Show { Timelines = { timeline } };

        var other = LedGeometry.From(RgbAndAww()); // has neither the device nor the group
        Assert.All(new ShowRenderer(show, other).At(timeline, 1, other), px => Assert.Equal(Rgb.Black, px));

        var home = Install(new VirtualDevice("tree", 3), new VirtualDevice("window", 3));
        home.DeviceGroups["left side"] = ["tree"];
        var g = LedGeometry.From(home);
        Assert.Equal([Rgb.White, Rgb.White, Rgb.White, Rgb.Black, Rgb.Black, Rgb.Black], new ShowRenderer(show, g).At(timeline, 1, g));
    }
}
