using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class CatalogTests
{
    private const int Frames = 60; // 2 s at 30 fps

    /// <summary>400 LEDs of one device wound up a cone: evenly spaced in height, radius shrinking to the tip.</summary>
    internal static LedGeometry Cone()
    {
        var inst = new Installation();
        for (int i = 0; i < 400; i++)
        {
            float h = i / 399f, r = 0.5f * (1f - h) + 0.02f, a = i * 0.35f;
            inst.Leds.Add(new Led { Ref = new LedRef("tree", i), Position = new Vector3(r * MathF.Cos(a), h * 1.5f, r * MathF.Sin(a)) });
        }
        return LedGeometry.From(inst);
    }

    private static MusicFrame Music(double t) => new(
        0.5f + 0.5f * MathF.Sin((float)t * 3f), 0.5f + 0.5f * MathF.Sin((float)t * 5f), 0.5f + 0.5f * MathF.Sin((float)t * 7f),
        0.5f + 0.4f * MathF.Sin((float)t * 2f), 1f - (float)(t * 2 % 1), false, false);

    private static Rgba[][] Run(Effect e, int seed = 1, int frames = Frames, Func<double, MusicFrame>? music = null)
    {
        var c = new EffectContext { Geometry = Cone(), Seed = seed, Dt = 1 / 30.0 };
        var below = new Rgb[c.Geometry.Count];
        var result = new Rgba[frames][];
        for (int f = 0; f < frames; f++)
        {
            c.Time = f / 30.0;
            c.Music = (music ?? Music)(c.Time);
            result[f] = new Rgba[c.Geometry.Count];
            e.Render(c, c.Time, below, result[f]);
        }
        return result;
    }

    private static Effect Create(string typeName) => EffectRegistry.All.Single(i => i.TypeName == typeName).Create();

    public static TheoryData<string> AllTypes => [.. EffectRegistry.All.Select(i => i.TypeName)];
    /// <summary>Effects that draw something by themselves; modifiers only change what is below them (see ModifierTests).</summary>
    public static TheoryData<string> SourceTypes => [.. EffectRegistry.All.Where(i => i.Family != "Modifier").Select(i => i.TypeName)];
    public static TheoryData<string> RandomTypes => [.. EffectRegistry.All.Where(i => i.Family == "Random").Select(i => i.TypeName)];

    [Fact]
    public void Registry_ListsEveryEffectOnce()
    {
        Assert.Equal(30, EffectRegistry.All.Count);
        Assert.Equal(30, EffectRegistry.All.Select(i => i.TypeName).Distinct().Count());
        Assert.Equal(30, EffectRegistry.All.Select(i => i.Create().GetType()).Distinct().Count());
        Assert.Equal(["Classic", "Expression", "Math", "Modifier", "Music", "Random", "Shape"], EffectRegistry.All.Select(i => i.Family).Distinct().Order());
        Assert.Equal(5, RandomTypes.Count);
    }

    [Theory, MemberData(nameof(SourceTypes))]
    public void Renders_FiniteInRangeAndVisible(string typeName)
    {
        var frames = Run(Create(typeName));
        Assert.All(frames, f => Assert.All(f, px =>
        {
            Assert.InRange(px.R, 0f, 1f); // InRange also rejects NaN
            Assert.InRange(px.G, 0f, 1f);
            Assert.InRange(px.B, 0f, 1f);
            Assert.InRange(px.A, 0f, 1f);
        }));
        Assert.Contains(frames, f => f.Any(px => px.A > 0.2f && px.R + px.G + px.B > 0.2f));
    }

    [Theory, MemberData(nameof(AllTypes))]
    public void SameSeed_RendersIdenticalFrames(string typeName)
    {
        var a = Run(Create(typeName));
        var b = Run(Create(typeName));
        for (int f = 0; f < Frames; f++) Assert.Equal(a[f], b[f]);
    }

    [Theory, MemberData(nameof(AllTypes))]
    public void Seeking_RendersTheSameFrameAsPlayingThrough(string typeName)
    {
        var played = Run(Create(typeName));
        var e = Create(typeName);
        var c = new EffectContext { Geometry = Cone(), Seed = 1, Dt = 1 / 30.0, Time = 45 / 30.0, Music = Music(45 / 30.0) };
        var jumped = new Rgba[c.Geometry.Count];
        e.Render(c, c.Time, new Rgb[c.Geometry.Count], jumped);
        Assert.Equal(played[45], jumped);
    }

    [Theory, MemberData(nameof(RandomTypes))]
    public void DifferentSeed_RendersDifferentFrames(string typeName)
    {
        var a = Run(Create(typeName), seed: 1);
        var b = Run(Create(typeName), seed: 2);
        Assert.Contains(Enumerable.Range(0, Frames), f => !a[f].SequenceEqual(b[f]));
    }

    [Theory, MemberData(nameof(AllTypes))]
    public void RoundTripsThroughJson(string typeName)
    {
        var e = Create(typeName);
        e.Params["extra"] = new ConstantParam(0.25f);
        string json = JsonSerializer.Serialize(e, EffectJson.Options);
        var back = JsonSerializer.Deserialize<Effect>(json, EffectJson.Options)!;
        Assert.IsType(e.GetType(), back);
        Assert.Equal(e.Params, back.Params);
        Assert.Equal(json, JsonSerializer.Serialize(back, EffectJson.Options));
    }

    [Fact]
    public void HeightGradient_BottomDiffersFromTop()
    {
        var f = Run(new HeightGradient(), frames: 1)[0];
        Assert.NotEqual(f[0], f[^1]);
    }

    [Fact]
    public void VuFill_HalfLevel_LightsLowerHalf()
    {
        var f = Run(new VuFill(), frames: 1, music: _ => MusicFrame.Silent with { Level = 0.5f })[0];
        int lit = f.Count(px => px.A > 0f);
        Assert.InRange(lit, 160, 240);
        Assert.True(f[0].A > 0f && f[^1].A == 0f);
    }

    [Fact]
    public void Sparkle_DefaultDensity_LightsFewLeds()
    {
        var frames = Run(new Sparkle());
        Assert.All(frames, f => Assert.InRange(f.Count(px => px.A > 0f), 0, 79));
        Assert.Contains(frames, f => f.Any(px => px.A > 0.5f));
    }

    [Fact]
    public void Chase_FollowsChainOrder_NotPosition()
    {
        // Same positions, chain order reversed: the pattern must follow the local index.
        var g = Cone();
        var inst = new Installation();
        for (int i = 0; i < g.Count; i++)
            inst.Leds.Add(new Led { Ref = new LedRef("tree", g.Count - 1 - i), Position = g.Position[i] });
        var c = new EffectContext { Geometry = LedGeometry.From(inst) };
        var reversed = new Rgba[g.Count];
        new Chase().Render(c, 0.5, new Rgb[g.Count], reversed);
        Assert.Equal(Run(new Chase(), frames: 16)[15], Enumerable.Reverse(reversed));
    }
}
