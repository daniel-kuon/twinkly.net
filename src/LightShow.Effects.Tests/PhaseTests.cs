using LightShow.Core;

namespace LightShow.Effects.Tests;

public class PhaseTests
{
    private sealed class Probe : CatalogEffect
    {
        public Probe(ParamValue speed) => Params["speed"] = speed;
        public float At(double localTime, EffectContext? c = null) => Phase("speed", c ?? Context(localTime), localTime);
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) { }
    }

    private static EffectContext Context(double time, Func<double, MusicFrame>? musicAt = null, MusicFrame? music = null) =>
        new() { Geometry = CatalogTests.Cone(), Time = time, MusicAt = musicAt, Music = music ?? MusicFrame.Silent };

    /// <summary>1 cycle/s for the first 5 s, then 2 cycles/s.</summary>
    private static KeyframeParam OneThenTwo() => new([new(0, 1f), new(5, 1f), new(5, 2f)]);

    [Fact]
    public void ConstantSpeed_IsSpeedTimesTime()
    {
        var p = new Probe(new ConstantParam(0.25f));
        Assert.Equal(0.25f * 7.3f, p.At(7.3), 1e-6f);
        Assert.Equal(0f, p.At(0));
    }

    [Fact]
    public void KeyframedSpeed_AcceleratesWithoutJumping()
    {
        var p = new Probe(OneThenTwo());
        float previous = p.At(4.5);
        for (int frame = 271; frame <= 330; frame++) // 4.5 s .. 5.5 s at 60 fps
        {
            float now = p.At(frame / 60.0);
            Assert.InRange(now - previous, 0.9f / 60f, 2.1f / 60f);
            previous = now;
        }
        Assert.Equal(15f, p.At(10), 0.02f);
    }

    [Fact]
    public void Phase_IsTheSameHoweverTheTimeWasReached()
    {
        var stepped = new Probe(OneThenTwo());
        float last = 0f;
        for (int frame = 0; frame <= 240; frame++) last = stepped.At(frame / 30.0);

        Assert.Equal(new Probe(OneThenTwo()).At(8), last);              // seek straight to 8 s
        Assert.Equal(new Probe(OneThenTwo()).At(3.21), stepped.At(3.21)); // jump back
        Assert.Equal(last, stepped.At(8));                               // and forward again

        stepped.Reset();
        Assert.Equal(last, stepped.At(8));
    }

    [Fact]
    public void MusicBoundSpeed_UsesMusicOfThePast()
    {
        // The clip starts at show time 100; the music is silent until 105, then at full level.
        MusicFrame At(double time) => MusicFrame.Silent with { Level = time < 105 ? 0f : 1f };
        var speed = new MusicParam(MusicInput.Level, 0f, 2f);
        Assert.Equal(10f, new Probe(speed).At(10, Context(110, At)), 0.05f);

        // Without history the current frame stands in for the past.
        Assert.Equal(10f, new Probe(speed).At(10, Context(110, music: MusicFrame.Silent with { Level = 0.5f })), 0.01f);
    }

    [Fact]
    public void Effects_WithKeyframedSpeed_RenderTheSameAfterSeeking()
    {
        foreach (var info in EffectRegistry.All)
        {
            Effect Make()
            {
                var e = info.Create();
                foreach (string name in new[] { "speed", "rate", "colorSpeed" })
                    if (e.Params.ContainsKey(name)) e.Params[name] = new KeyframeParam([new(0, 0.2f), new(4, 3f)]);
                return e;
            }
            Rgba[] Render(Effect e, double t)
            {
                var c = Context(t, music: new MusicFrame(0.5f, 0.5f, 0.5f, 0.5f, 0.5f, false, false));
                var output = new Rgba[c.Geometry.Count];
                e.Render(c, t, new Rgb[c.Geometry.Count], output);
                return output;
            }

            var played = Make();
            Rgba[] last = [];
            for (int frame = 0; frame <= 45; frame++) last = Render(played, frame / 15.0);
            Assert.Equal(Render(Make(), 3.0), last);
        }
    }

    [Fact]
    public void A_formula_speed_first_rendered_a_day_in_is_fast_and_on_pace()
    {
        const double Day = 86400;
        static PlaneSweep Sweep(ParamValue speed)
        {
            var sweep = new PlaneSweep();
            sweep.Params["speed"] = speed;
            return sweep;
        }
        Rgba[] Render(Effect e, double t)
        {
            var c = Context(t);
            var output = new Rgba[c.Geometry.Count];
            e.Render(c, t, new Rgb[c.Geometry.Count], output);
            return output;
        }
        Render(Sweep(new ExpressionParam("0.25 + 0*t")), 1); // JIT, also of the formula
        var a = Sweep(new ExpressionParam("0.25 + 0*t"));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var first = Render(a, Day);
        watch.Stop();
        var b = Sweep(new ConstantParam(0.25f));

        // At a whole number of sweeps the band is just outside; 0.4 s later it is on the LEDs.
        AssertSame(Render(b, Day), first);
        var lit = Render(b, Day + 0.4);
        Assert.Contains(lit, c => c.A > 0.1f);
        AssertSame(lit, Render(a, Day + 0.4));
        static void AssertSame(Rgba[] expected, Rgba[] actual)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].R, actual[i].R, 1e-3f);
                Assert.Equal(expected[i].G, actual[i].G, 1e-3f);
                Assert.Equal(expected[i].B, actual[i].B, 1e-3f);
                Assert.Equal(expected[i].A, actual[i].A, 1e-3f);
            }
        }
        // The plan's bound, kept: beside the rest of the project (a Debug build) this took under 1 ms in three runs,
        // 260 ms before the fix. Should it prove flaky, the rule is 4 x the median measured that way.
        Assert.True(watch.ElapsedMilliseconds < 50, $"{watch.ElapsedMilliseconds} ms");
    }
}
