using System.Numerics;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class ModifierTests
{
    private static readonly LedGeometry Line = Kit.Line();

    /// <summary>White on LEDs <paramref name="from"/>..<paramref name="to"/> of the line for the first 0.1 s, with <paramref name="modifier"/> on top.</summary>
    private static Timeline FlashUnder(Effect modifier, int from, int to, double flash = 0.1)
    {
        var source = Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White), duration: flash));
        source.Mask = new ChainRangeMask("a", from, to);
        return Kit.Timeline(source, Kit.Track(1, Kit.Clip(modifier)));
    }

    private static Rgb[] Play(Timeline t, double to, LedGeometry? g = null) =>
        new ShowRenderer(new Show(), g ?? Line).Play(t, to, 30, g ?? Line);

    private static int Brightest(Rgb[] frame) => Array.IndexOf(frame, frame.MaxBy(c => c.R + c.G + c.B));

    [Fact]
    public void Trail_FadesAfterTheSourceIsGone()
    {
        var t = FlashUnder(new Trail().With(("decay", 0.25f)), 0, 30, flash: 1);
        Assert.Equal(1f, Play(t, 0.5)[0].R, 1e-5f);
        Assert.Equal(0.5f, Play(t, 1.5)[0].R, 0.02f);   // 0.25 ^ 0.5 s
        Assert.Equal(0.25f, Play(t, 2.0)[0].R, 0.02f);  // 0.25 ^ 1 s
    }

    [Fact]
    public void Trail_NeverDarkensWhatIsBelow()
    {
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Red, 0.5f))), Kit.Track(1, Kit.Clip(new Trail())));
        Assert.All(Play(t, 1), c => Assert.Equal(new Rgb(0.5f, 0, 0), c));
    }

    [Fact]
    public void Fps_Independent()
    {
        static Timeline SweepWithTrail() => Kit.Timeline(
            Kit.Track(0, Kit.Clip(new PlaneSweep().With(("speed", 1f), ("width", 0.1f)))),
            Kit.Track(1, Kit.Clip(new Trail())));
        var g = CatalogTests.Cone();

        var slow = new ShowRenderer(new Show(), g).Play(SweepWithTrail(), 2, 15, g);
        var fast = new ShowRenderer(new Show(), g).Play(SweepWithTrail(), 2, 60, g);

        Kit.AssertClose(fast, slow, 0.02f);
        // The trail really is there: more LEDs are lit than the sweep alone lights.
        var bare = new ShowRenderer(new Show(), g).At(Kit.Timeline(SweepWithTrail().Tracks[0]), 2, g);
        Assert.True(fast.Count(c => c.R > 0.05f) > bare.Count(c => c.R > 0.05f) + 20);
    }

    [Fact]
    public void Modifier_OnItsOwn_GivesTheSameFrameAtAnyFrameRate()
    {
        // Without a ShowRenderer the modifier catches up by itself, holding what is below still.
        Rgba Run(double fps)
        {
            var trail = new Trail().With(("decay", 0.25f));
            var c = new EffectContext { Geometry = Line };
            var below = new Rgb[Line.Count];
            var output = new Rgba[Line.Count];
            for (int f = 0; f <= (int)(2 * fps); f++)
            {
                double time = f / fps;
                below.AsSpan().Fill(time < 0.99 ? Rgb.White : Rgb.Black);
                Array.Clear(output);
                trail.Render(c, time, below, output);
            }
            return output[0];
        }
        Assert.Equal(Run(60).R, Run(15).R, 0.03f);
        Assert.Equal(0.25f, Run(60).R, 0.02f);
    }

    private static int[] LitIn(Rgb[] frame) => [.. Enumerable.Range(0, frame.Length).Where(i => frame[i].R > 0.3f)];

    [Fact]
    public void Fall_DropsWhatIsLitAsOnePieceAndItComesToRestOnTheFloor()
    {
        // LEDs 26 to 30 (1.3 to 1.5 m) at 3 m/s²: on the floor after 0.93 s, then up to 0.49 × 1.3 m at 1.58 s.
        Timeline Make() => FlashUnder(new Fall().With(("gravity", 3f), ("bounce", 0.7f)), 26, 30, flash: 100);

        Assert.Equal([26, 27, 28, 29, 30], LitIn(Play(Make(), 0)));
        foreach (var (time, bottom) in new[] { (0.5, 18), (0.93, 0), (1.58, 13), (15.0, 0) })
        {
            var lit = LitIn(Play(Make(), time));
            Assert.InRange(lit.Length, 4, 6); // the piece itself: no line, no spark, nothing left where it was
            Assert.Equal(lit.Length - 1, lit[^1] - lit[0]);
            Assert.InRange(lit[0], bottom - 2, bottom + 2);
        }
    }

    [Fact]
    public void Fall_LeavesADimBackgroundInPlaceAndDropsAgainAfterTheDark()
    {
        var ball = Kit.Track(1, Kit.Clip(Kit.Solid(Rgb.White), duration: 2), Kit.Clip(Kit.Solid(Rgb.White), start: 2.5, duration: 2));
        ball.Mask = new ChainRangeMask("a", 26, 30);
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White, 0.1f))), ball,
            Kit.Track(2, Kit.Clip(new Fall().With(("gravity", 3f), ("bounce", 0f), ("threshold", 0.2f)))));
        var down = Play(t, 1.5);
        Assert.Equal([0, 1, 2, 3, 4], LitIn(down));
        Assert.Equal(0.1f, down[15].R, 0.001f);
        Assert.InRange(LitIn(Play(t, 2.55))[0], 25, 26); // the second one starts at the top
        Assert.Equal([0, 1, 2, 3, 4], LitIn(Play(t, 4)));
    }

    [Fact]
    public void Gravity_ParticlesFallBounceAndFade()
    {
        // Dropped from 1.5 m at 3 m/s²: on the floor after 1 s, then back up to about 0.7 m at 1.7 s.
        Timeline Make() => FlashUnder(
            new Gravity().With(("rate", 60f), ("gravity", 3f), ("bounce", 0.7f), ("lifetime", 5f), ("size", 0.1f)), 30, 30);

        var early = Play(Make(), 0.3);
        Assert.InRange(Brightest(early), 26, 30);
        Assert.Equal(Rgb.Black, early[10]);

        Assert.InRange(Brightest(Play(Make(), 1.0)), 0, 3);
        Assert.InRange(Brightest(Play(Make(), 1.7)), 11, 17);
        Assert.All(Play(Make(), 5.3), c => Assert.Equal(Rgb.Black, c));
    }

    [Fact]
    public void Gravity_IgnoresLedsBelowTheThreshold()
    {
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White, 0.3f), duration: 0.5)), Kit.Track(1, Kit.Clip(new Gravity().With(("rate", 60f)))));
        Assert.All(Play(t, 1), c => Assert.Equal(Rgb.Black, c));
    }

    [Fact]
    public void Gravity_KeepsTheSourceColor()
    {
        var source = Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Green), duration: 0.1));
        source.Mask = new ChainRangeMask("a", 30, 30);
        var o = Play(Kit.Timeline(source, Kit.Track(1, Kit.Clip(new Gravity().With(("rate", 60f))))), 0.5);
        var lit = o[Brightest(o)];
        Assert.True(lit.G > 0.2f);
        Assert.Equal(0f, lit.R);
        Assert.Equal(0f, lit.B);
    }

    [Fact]
    public void Drift_MovesParticlesAtConstantVelocity()
    {
        var t = FlashUnder(new Drift().With(("rate", 60f), ("vy", 0.5f), ("lifetime", 5f), ("size", 0.1f)), 0, 0);
        Assert.InRange(Brightest(Play(t, 2)), 19, 22); // 1 m up after 2 s
    }

    [Fact]
    public void Drift_SpinsParticlesAroundTheVerticalAxis()
    {
        // 36 LEDs on a ring, 10° apart; a quarter turn per second.
        var inst = new Installation();
        for (int i = 0; i < 36; i++)
            inst.Leds.Add(new Led { Ref = new LedRef("a", i), Position = new Vector3(0.5f * MathF.Cos(i * MathF.PI / 18), 0, 0.5f * MathF.Sin(i * MathF.PI / 18)) });
        var ring = LedGeometry.From(inst);

        var t = FlashUnder(new Drift().With(("rate", 60f), ("vy", 0f), ("spin", MathF.PI / 2), ("lifetime", 5f), ("size", 0.1f)), 0, 0);
        Assert.InRange(Brightest(Play(t, 1, ring)), 8, 10);
    }

    [Fact]
    public void Spread_BlendsEachLedTowardItsNeighbors()
    {
        Rgb[] Render(float amount)
        {
            var source = Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White)));
            source.Mask = new ChainRangeMask("a", 10, 10);
            return Play(Kit.Timeline(source, Kit.Track(1, Kit.Clip(new Spread().With(("amount", amount))))), 0);
        }

        var full = Render(1f);
        Assert.Equal(0f, full[10].R, 1e-5f);          // none of its 6 neighbors is lit
        Assert.Equal(1 / 6f, full[9].R, 1e-5f);       // one of 6 neighbors is lit
        Assert.Equal(1 / 6f, full[13].R, 1e-5f);
        Assert.Equal(0f, full[14].R, 1e-5f);

        var half = Render(0.5f);
        Assert.Equal(0.5f, half[10].R, 1e-5f);
        Assert.Equal(1 / 12f, half[9].R, 1e-5f);
    }

    [Fact]
    public void Modifiers_AreInTheRegistry()
    {
        Assert.Equal(["drift", "fall", "gravity", "spread", "trail"],
            EffectRegistry.All.Where(i => i.Family == "Modifier").Select(i => i.TypeName).Order());
        Assert.All(EffectRegistry.All.Where(i => i.Family == "Modifier"), i => Assert.IsAssignableFrom<Modifier>(i.Create()));
    }
}
