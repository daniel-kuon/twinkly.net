using System.Numerics;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class BakeIsolationTests
{
    private static Installation Tree()
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "", "A", 40, ColorFormat.Rgb)]);
        for (int i = 0; i < inst.Leds.Count; i++) inst.Leds[i].Position = new Vector3(0, i * 0.03f, 0);
        return inst;
    }

    /// <summary>A sweep whose speed follows the music, under falling particles: both remember what was played before.</summary>
    private static Timeline MusicDriven()
    {
        var sweep = new PlaneSweep();
        sweep.Params["speed"] = new MusicParam(MusicInput.Level, 0.1f, 1f);
        return Kit.Timeline(Kit.Track(0, Kit.Clip(sweep)), Kit.Track(1, Kit.Clip(new Gravity().With(("threshold", 0.2f)))));
    }

    private static MusicFrame Loud(double t) => MusicFrame.Silent with { Level = 0.5f + 0.4f * MathF.Sin((float)t * 2f) };

    private static Rgb[] PlayLive(ShowRenderer r, Timeline t, double from, double to, LedGeometry g)
    {
        var o = new Rgb[g.Count];
        for (int f = (int)Math.Round(from * 30); f <= (int)Math.Round(to * 30); f++)
            r.RenderTimeline(t, f / 30.0, Loud(f / 30.0), o);
        return o;
    }

    [Fact]
    public void Bake_AfterLivePlay_EqualsAFreshBake()
    {
        var inst = Tree();
        var g = LedGeometry.From(inst);
        var fresh = Baker.Render(new ShowRenderer(new Show(), g), MusicDriven(), 10, 12, 15, inst, 3382);
        Assert.Contains(fresh["a"], f => f.Any(c => c != Rgb.Black));

        var t = MusicDriven();
        var live = new ShowRenderer(new Show(), g) { MusicAt = Loud };
        PlayLive(live, t, 0, 10, g);
        var baked = Baker.Render(live, t, 10, 12, 15, inst, 3382);

        Assert.Equal(fresh["a"].Count, baked["a"].Count);
        for (int f = 0; f < fresh["a"].Count; f++) Assert.Equal(fresh["a"][f], baked["a"][f]);
    }

    [Fact]
    public void Bake_LeavesLivePlaybackUntouched()
    {
        var inst = Tree();
        var g = LedGeometry.From(inst);
        var undisturbed = PlayLive(new ShowRenderer(new Show(), g) { MusicAt = Loud }, MusicDriven(), 0, 10.5, g);

        var t = MusicDriven();
        var live = new ShowRenderer(new Show(), g) { MusicAt = Loud };
        PlayLive(live, t, 0, 10, g);
        Baker.Render(live, t, 9, 10, 15, inst, 3382); // ends just before the live position: no seek to hide behind
        var after = PlayLive(live, t, 10 + 1 / 30.0, 10.5, g);

        Assert.Contains(undisturbed, c => c != Rgb.Black);
        Assert.Equal(undisturbed, after);
    }

    [Fact]
    public void Bake_PlaysTheGroupsOfTheShow()
    {
        var inst = Tree();
        var show = new Show();
        show.Groups.Add(new GroupDefinition { Id = "g", Length = 1, Content = Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Green)))) });
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(new GroupInstanceEffect { DefinitionId = "g" })));
        var baked = Baker.Render(new ShowRenderer(show, LedGeometry.From(inst)), t, 0, 1, 2, inst, 3382);
        Assert.All(baked["a"], f => Assert.All(f, c => Assert.Equal(Kit.Green, c)));
    }

    [Fact]
    public void Bake_LedOfAnUnknownDevice_SaysWhich()
    {
        var inst = Tree();
        inst.Leds[7].Ref = new LedRef("ghost", 3);
        var ex = Assert.Throws<ArgumentException>(() =>
            Baker.Render(new ShowRenderer(new Show(), LedGeometry.From(inst)), Kit.Timeline(), 0, 1, 2, inst, 3382));
        Assert.Contains("ghost", ex.Message);

        inst.Leds[7].Ref = new LedRef("a", 40); // one past the end
        ex = Assert.Throws<ArgumentException>(() =>
            Baker.Render(new ShowRenderer(new Show(), LedGeometry.From(inst)), Kit.Timeline(), 0, 1, 2, inst, 3382));
        Assert.Contains("40", ex.Message);
    }

    [Theory, InlineData(0, 0, 10), InlineData(double.NaN, 0, 10), InlineData(30, 5, 5), InlineData(30, 6, 5)]
    [InlineData(30, 0, double.PositiveInfinity), InlineData(30, double.NegativeInfinity, 5)]
    public void Baker_refuses_a_bake_of_no_frames(double fps, double from, double to)
    {
        var inst = Tree();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Baker.Render(new ShowRenderer(new Show(), LedGeometry.From(inst)), Kit.Timeline(), from, to, fps, inst, 3382));
    }
}
