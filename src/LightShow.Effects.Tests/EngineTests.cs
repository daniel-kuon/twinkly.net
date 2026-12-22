using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class EngineTests
{
    /// <summary>Fills every LED with <see cref="Color"/> at alpha = param "alpha" (default 1).</summary>
    private sealed class SolidEffect : Effect
    {
        public Rgb Color { get; set; }

        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
        {
            float a = P("alpha", c, localTime, 1f);
            output.Fill(new Rgba(Color.R, Color.G, Color.B, a));
        }
    }

    static EngineTests() => EffectJson.Register<SolidEffect>("test-solid");

    private static readonly Rgb Red = new(1, 0, 0), Green = new(0, 1, 0), Blue = new(0, 0, 1);

    /// <summary>11 LEDs on a vertical line, y = 0, 0.1 … 1.0.</summary>
    private static EffectContext Line(MusicFrame? music = null)
    {
        var inst = new Installation();
        for (int i = 0; i < 11; i++)
            inst.Leds.Add(new Led { Ref = new LedRef("a", i), Position = new Vector3(0, i * 0.1f, 0) });
        return new EffectContext { Geometry = LedGeometry.From(inst), Music = music ?? MusicFrame.Silent };
    }

    private static Layer Solid(Rgb color, int priority = 0, BlendMode blend = BlendMode.Replace, float alpha = 1f)
    {
        var e = new SolidEffect { Color = color };
        e.Params["alpha"] = new ConstantParam(alpha);
        return new Layer { Content = e, Priority = priority, Blend = blend };
    }

    private static Rgb[] Compose(EffectContext c, params Layer[] layers)
    {
        var output = new Rgb[c.Geometry.Count];
        output.AsSpan().Fill(Rgb.White); // Compose must start from black itself
        Compositor.Compose(layers.Select(l => (l, 0.0)), c, output);
        return output;
    }

    private static void AssertRgb(Rgb expected, Rgb actual)
    {
        Assert.Equal(expected.R, actual.R, 1e-5f);
        Assert.Equal(expected.G, actual.G, 1e-5f);
        Assert.Equal(expected.B, actual.B, 1e-5f);
    }

    [Fact]
    public void Compose_ReplaceOverridesLowerPriority()
    {
        var o = Compose(Line(), Solid(Red, 0), Solid(Green, 1));
        Assert.All(o, c => AssertRgb(Green, c));
    }

    [Fact]
    public void Compose_ReplaceBlendsByAlphaAndOpacity()
    {
        var top = Solid(Green, 1, alpha: 0.5f);
        top.Opacity = 0.5f;
        var o = Compose(Line(), Solid(Red, 0), top);
        Assert.All(o, c => AssertRgb(new Rgb(0.75f, 0.25f, 0), c));
    }

    [Fact]
    public void Compose_AddSums_AndClamps()
    {
        var o = Compose(Line(), Solid(new Rgb(0.6f, 0.2f, 0), 0), Solid(new Rgb(0.6f, 0.3f, 0), 1, BlendMode.Add));
        Assert.All(o, c => AssertRgb(new Rgb(1f, 0.5f, 0), c));
    }

    [Fact]
    public void Compose_MaskLimitsLayer()
    {
        var top = Solid(Green, 1);
        top.Mask = new SliceMask(Axis.Y, 0.5f, 0.1f);
        var o = Compose(Line(), Solid(Red, 0), top);
        for (int i = 0; i < o.Length; i++)
            AssertRgb(i == 5 ? Green : Red, o[i]);
    }

    [Fact]
    public void Compose_PriorityNotListOrder()
    {
        var o = Compose(Line(), Solid(Green, 5), Solid(Red, 1));
        Assert.All(o, c => AssertRgb(Green, c));
    }

    [Fact]
    public void Compose_SkipsDisabledAndZeroAlphaLayers()
    {
        var disabled = Solid(Green, 1);
        disabled.Enabled = false;
        var o = Compose(Line(), Solid(Red, 0), disabled, Solid(Blue, 2, alpha: 0f), Solid(Blue, 3, BlendMode.Add, alpha: 0f));
        Assert.All(o, c => AssertRgb(Red, c));
    }

    [Fact]
    public void Compose_PassesLowerCompositeAsBelow()
    {
        var o = Compose(Line(), Solid(Red, 0), new Layer { Content = new BelowDimmer(), Priority = 1 });
        Assert.All(o, c => AssertRgb(new Rgb(0.5f, 0, 0), c));
    }

    private sealed class BelowDimmer : Effect
    {
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
        {
            for (int i = 0; i < output.Length; i++)
                output[i] = new Rgba(below[i].R * 0.5f, below[i].G * 0.5f, below[i].B * 0.5f, 1f);
        }
    }

    [Fact]
    public void Keyframe_Interpolates()
    {
        var p = new KeyframeParam([new Keyframe(1, 10), new Keyframe(3, 20), new Keyframe(4, 0)]);
        var c = Line();
        Assert.Equal(10f, p.Eval(c, 0), 1e-5f);   // clamp before
        Assert.Equal(10f, p.Eval(c, 1), 1e-5f);
        Assert.Equal(15f, p.Eval(c, 2), 1e-5f);
        Assert.Equal(10f, p.Eval(c, 3.5), 1e-5f);
        Assert.Equal(0f, p.Eval(c, 99), 1e-5f);   // clamp after
    }

    [Fact]
    public void MusicParam_Maps()
    {
        var c = Line(MusicFrame.Silent with { Bass = 0.5f, BeatPulse = 1f });
        Assert.Equal(6f, new MusicParam(MusicInput.Bass, 2, 10).Eval(c, 0), 1e-5f);
        Assert.Equal(10f, new MusicParam(MusicInput.BeatPulse, 2, 10).Eval(c, 0), 1e-5f);
        Assert.Equal(2f, new MusicParam(MusicInput.Treble, 2, 10).Eval(c, 0), 1e-5f);
    }

    [Fact]
    public void Palette_Wraps()
    {
        var p = new Palette("t", [Red, Green, Blue]);
        AssertRgb(Red, p.Sample(0));
        AssertRgb(new Rgb(0.5f, 0.5f, 0), p.Sample(0.25f));
        AssertRgb(Green, p.Sample(0.5f));
        AssertRgb(p.Sample(0.25f), p.Sample(1.25f));
        AssertRgb(p.Sample(0.75f), p.Sample(-0.25f));
        Assert.Equal(["Rainbow", "Fire", "Ice", "Christmas", "Warm"], Palette.BuiltIn.Select(b => b.Name));
    }

    [Fact]
    public void Effect_JsonRoundTrip()
    {
        var effect = new SolidEffect { Color = new Rgb(0.1f, 0.2f, 0.3f) };
        effect.Params["alpha"] = new KeyframeParam([new Keyframe(0, 0), new Keyframe(2, 1)]);
        effect.Params["speed"] = new MusicParam(MusicInput.Bass, 1, 3);
        effect.Params["size"] = new ConstantParam(4);
        var layer = new Layer
        {
            Content = effect, Blend = BlendMode.Add, Opacity = 0.5f, Priority = 3, Enabled = false,
            Mask = new SphereMask(new Vector3(0.5f, 0.25f, 0.75f), 0.2f),
        };

        string json = JsonSerializer.Serialize(layer, EffectJson.Options);
        var back = JsonSerializer.Deserialize<Layer>(json, EffectJson.Options)!;

        var e = Assert.IsType<SolidEffect>(back.Content);
        Assert.Equal(effect.Color, e.Color);
        Assert.Equal(0.5f, e.P("alpha", Line(), 1, -1), 1e-5f);
        Assert.Equal(new MusicParam(MusicInput.Bass, 1, 3), e.Params["speed"]);
        Assert.Equal(new ConstantParam(4), e.Params["size"]);
        Assert.Equal(layer.Mask, back.Mask);
        Assert.Equal((BlendMode.Add, 0.5f, 3, false), (back.Blend, back.Opacity, back.Priority, back.Enabled));
        Assert.Contains("\"test-solid\"", json);
        Assert.Equal(json, JsonSerializer.Serialize(back, EffectJson.Options));
    }

    [Fact]
    public void Effect_UnregisteredType_FailsToSerialize() =>
        Assert.ThrowsAny<Exception>(() => JsonSerializer.Serialize<Effect>(new BelowDimmer(), EffectJson.Options));

    [Theory]
    [MemberData(nameof(AllMasks))]
    public void Mask_JsonRoundTrip(Mask mask) =>
        Assert.Equal(mask, JsonSerializer.Deserialize<Mask>(JsonSerializer.Serialize(mask, EffectJson.Options), EffectJson.Options));

    public static TheoryData<Mask> AllMasks =>
    [
        new SliceMask(Axis.Z, 0.5f, 0.1f), new BoxMask(Vector3.Zero, Vector3.One), new SphereMask(Vector3.One, 2),
        new HeightBandMask(0.1f, 0.2f), new AngleSectorMask(-1, 1), new ChainRangeMask("a", 2, 4),
    ];

    /// <summary>Unit square in x/z at two heights: 8 LEDs, two devices.</summary>
    private static LedGeometry Cube()
    {
        var inst = new Installation();
        int n = 0;
        foreach (float y in (float[])[0, 1])
            foreach (var (x, z) in ((float, float)[])[(1, 0), (0, 1), (-1, 0), (0, -1)])
                inst.Leds.Add(new Led { Ref = new LedRef(y == 0 ? "low" : "high", n++ % 4), Position = new Vector3(x + 10, y, z) });
        return LedGeometry.From(inst);
    }

    [Fact]
    public void Geometry_NormalizesAndMeasuresAroundVerticalAxis()
    {
        var g = Cube();
        Assert.Equal(8, g.Count);
        Assert.Equal(new Vector3(1, 0, 0.5f), g.Normalized[0]);   // x=11 of 9..11, y=0 of 0..1, z=0 of -1..1
        Assert.Equal(1f, g.Height[4]);
        Assert.All(g.Radius, r => Assert.Equal(1f, r, 1e-5f));
        Assert.Equal(0f, g.Angle[0], 1e-5f);
        Assert.Equal(MathF.PI / 2, g.Angle[1], 1e-5f);
        Assert.Equal(-MathF.PI / 2, g.Angle[3], 1e-5f);
        Assert.Equal(new LedRef("high", 1), g.Ref[5]);
        // LED 0's nearest: the one above (1), its ring neighbours (√2), those above them (√3), then opposite (2).
        Assert.Equal([4, 1, 3, 5, 7, 2], g.Neighbors[0]);
        Assert.Same(g.Neighbors, g.Neighbors);
    }

    [Fact]
    public void Geometry_DegenerateAxes_MapToHalf_AndEmptyWorks()
    {
        var g = Line().Geometry;
        Assert.Equal(new Vector3(0.5f, 0f, 0.5f), g.Normalized[0]);
        Assert.Equal(0f, g.Radius[3]);
        Assert.Equal(0, LedGeometry.From(new Installation()).Count);
    }

    [Fact]
    public void Masks_SelectByGeometry()
    {
        var g = Cube();
        int[] Hit(Mask m) => [.. Enumerable.Range(0, g.Count).Where(i => m.Weight(g, i) > 0)];

        Assert.Equal([4, 5, 6, 7], Hit(new HeightBandMask(0.5f, 1f)));
        Assert.Equal([0, 4], Hit(new BoxMask(new Vector3(0.9f, 0, 0), new Vector3(1, 1, 1))));
        Assert.Equal([0], Hit(new SphereMask(new Vector3(1, 0, 0.5f), 0.1f)));
        Assert.Equal([1, 5], Hit(new AngleSectorMask(1f, 2f)));
        Assert.Equal([2, 6], Hit(new AngleSectorMask(3f, -3f)));          // wraps across ±π
        Assert.Equal([5, 6], Hit(new ChainRangeMask("high", 1, 2)));
        Assert.Equal([1, 3, 5, 7], Hit(new SliceMask(Axis.X, 0.5f, 0.2f)));
    }

    private static LedGeometry At(IEnumerable<Vector3> positions)
    {
        var inst = new Installation();
        foreach (var p in positions) inst.Leds.Add(new Led { Ref = new LedRef("a", inst.Leds.Count), Position = p });
        return LedGeometry.From(inst);
    }

    [Fact]
    public void Neighbors_match_brute_force_and_5000_build_fast()
    {
        // 500 LEDs on a 0.1 m grid: many are equally far, so the order on ties shows.
        var g = At(from z in Enumerable.Range(0, 5) from y in Enumerable.Range(0, 10) from x in Enumerable.Range(0, 10)
                   select new Vector3(x * 0.1f, y * 0.1f, z * 0.1f));
        var distance = new float[g.Count];
        for (int i = 0; i < g.Count; i++)
        {
            // The table as it was built before: every LED sorted by distance, then index; the LED itself first and skipped.
            var order = Enumerable.Range(0, g.Count).ToArray();
            for (int j = 0; j < g.Count; j++)
                distance[j] = j == i ? float.NegativeInfinity : Vector3.DistanceSquared(g.Position[i], g.Position[j]);
            Array.Sort(order, (a, b) => distance[a] != distance[b] ? distance[a].CompareTo(distance[b]) : a.CompareTo(b));
            Assert.Equal(order[1..7], g.Neighbors[i]);
        }

        var random = new Random(5);
        var big = At(Enumerable.Range(0, 5000).Select(_ => new Vector3(random.NextSingle(), random.NextSingle() * 2, random.NextSingle())));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var table = big.Neighbors;
        watch.Stop();
        Assert.Equal(5000, table.Length);
        // The plan's bound, kept: beside the rest of the project (a Debug build) this took 232 to 249 ms in three runs,
        // 2582 ms before the fix. Should it prove flaky, the rule is 4 x the median measured that way.
        Assert.True(watch.ElapsedMilliseconds < 400, $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void A_6000_led_scene_allocates_no_per_led_arrays_per_frame()
    {
        var g = At(Enumerable.Range(0, 6000).Select(i => new Vector3(i % 20 * 0.05f, i / 20 * 0.01f, 0)));
        var scene = new Scene { Layers = [Solid(Red, 0), Solid(Green, 1, BlendMode.Add, 0.5f), Solid(Blue, 2, alpha: 0.5f)] };
        var r = new ShowRenderer(new Show(), g);
        var output = new Rgb[g.Count];
        for (int f = 0; f < 10; f++) r.RenderScene(scene, f / 60.0, MusicFrame.Silent, output);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int f = 10; f < 130; f++) r.RenderScene(scene, f / 60.0, MusicFrame.Silent, output);
        long bytesPerFrame = (GC.GetAllocatedBytesForCurrentThread() - before) / 120;

        AssertRgb(new Rgb(0.5f, 0.25f, 0.5f), output[0]); // red, + half green, then half covered by blue
        Assert.True(bytesPerFrame < 16_000, $"{bytesPerFrame} B");
    }

    [Fact]
    public void An_led_without_a_position_does_not_block_the_neighbours_of_the_others()
    {
        // LED 0 was never placed (NaN); the others sit on a line 12.5 cm apart.
        var g = At(Enumerable.Range(0, 10).Select(i => i == 0 ? new Vector3(float.NaN) : new Vector3(i * 0.125f, 0, 0)));

        Assert.Equal([4, 6, 3, 7, 2, 8], g.Neighbors[5]);
        Assert.Equal([2, 3, 4, 5, 6, 7], g.Neighbors[1]);
        Assert.Equal(6, g.Neighbors[0].Length);
    }
}
