using System.Diagnostics;
using System.Numerics;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class SeekTests
{
    /// <summary>Counts how often it is rendered.</summary>
    private sealed class Counting : Effect
    {
        public int Renders;
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) => Renders++;
    }

    private static Timeline Under(Effect modifier, double duration = 300) => Kit.Timeline(
        Kit.Track(0, Kit.Clip(new Sparkle { Color = Rgb.White }.With(("density", 0.5f)), duration: duration)),
        Kit.Track(1, Kit.Clip(modifier, duration: duration)));

    [Fact]
    public void Seek_PastTheMemoryHorizon_Gravity_MatchesStraightPlayExactly()
    {
        var g = CatalogTests.Cone();
        var straight = new ShowRenderer(new Show(), g).Play(Under(new Gravity()), 8, 30, g);
        Assert.Contains(straight, c => c.R > 0.1f);

        var r = new ShowRenderer(new Show(), g);
        var t = Under(new Gravity());
        r.At(t, 0, g);
        Kit.AssertClose(straight, r.At(t, 8, g), 1e-4f);
    }

    [Fact]
    public void Seek_PastTheMemoryHorizon_Trail_MatchesStraightPlayWithinOneByteStep()
    {
        // Trail's horizon is the time until its glow has faded below 1/255, so a seek may be off by up to that much.
        var g = CatalogTests.Cone();
        var straight = new ShowRenderer(new Show(), g).Play(Under(new Trail().With(("decay", 0.3f))), 12, 30, g);

        var r = new ShowRenderer(new Show(), g);
        var t = Under(new Trail().With(("decay", 0.3f)));
        r.At(t, 0, g);
        Kit.AssertClose(straight, r.At(t, 12, g), 1f / 255f);
    }

    [Fact]
    public void Seek_150sIntoAGravityClip_TakesUnderASecond()
    {
        var g = CatalogTests.Cone();
        var r = new ShowRenderer(new Show(), g);
        var t = Under(new Gravity());
        r.At(t, 0, g);
        r.At(t, 1, g); // warm up (JIT, neighbor table)

        var watch = Stopwatch.StartNew();
        var frame = r.At(t, 150, g);
        watch.Stop();

        Assert.Contains(frame, c => c.R > 0.1f);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"Seek took {watch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void MemorySeconds_PerModifier()
    {
        Assert.Equal(2.0, new Gravity().With(("lifetime", 2f)).GetMemorySeconds(), 3);
        Assert.Equal(3.0, new Drift().With(("lifetime", 3f)).GetMemorySeconds(), 3);
        Assert.Equal(0.0, new Spread().GetMemorySeconds());
        Assert.Equal(Math.Log(1 / 255.0) / Math.Log(0.2), new Trail().With(("decay", 0.2f)).GetMemorySeconds(), 3);
        Assert.Equal(double.PositiveInfinity, new Trail().With(("decay", 1f)).GetMemorySeconds());

        // A lifetime that changes over time counts with its largest value.
        var keyed = new Gravity();
        keyed.Params["lifetime"] = new KeyframeParam([new(0, 1f), new(10, 4f)]);
        Assert.Equal(4.0, keyed.GetMemorySeconds(), 3);
    }

    [Fact]
    public void LiveMode_ForwardJump_RendersOneStepWithoutReplay()
    {
        var counter = new Counting();
        var t = Kit.Timeline(
            Kit.Track(0, Kit.Clip(counter, duration: 1000)),
            Kit.Track(1, Kit.Clip(new Gravity().With(("lifetime", 30f)), duration: 1000)));
        var r = new ShowRenderer(new Show(), Kit.Line()) { LiveMode = true };
        var g = Kit.Line();
        r.At(t, 0, g);
        r.At(t, 1 / 60.0, g);

        int before = counter.Renders;
        r.At(t, 500, g); // e.g. the app was suspended
        Assert.Equal(1, counter.Renders - before);

        r.At(t, 500 + 1 / 60.0, g); // and playback carries on step by step
        Assert.Equal(2, counter.Renders - before);
    }

    /// <summary>Like <see cref="Counting"/>, but can be saved, so it can sit inside a group.</summary>
    public sealed class CountingInGroup : Effect
    {
        public static int Renders;
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) => Renders++;
    }

    [Fact]
    public void LiveMode_ForwardJump_DoesNotReplayInsideGroupsEither()
    {
        EffectJson.Register<CountingInGroup>("test.countingInGroup");
        var show = new Show();
        show.Groups.Add(new GroupDefinition
        {
            Id = "g", Length = 1000,
            Content = Kit.Timeline(
                Kit.Track(0, Kit.Clip(new CountingInGroup(), duration: 1000)),
                Kit.Track(1, Kit.Clip(new Gravity().With(("lifetime", 30f)), duration: 1000))),
        });
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(new GroupInstanceEffect { DefinitionId = "g" }, duration: 1000)));
        var g = Kit.Line();
        var r = new ShowRenderer(show, g) { LiveMode = true };
        r.At(t, 0, g);
        r.At(t, 1 / 60.0, g);

        int before = CountingInGroup.Renders;
        r.At(t, 500, g);
        Assert.Equal(1, CountingInGroup.Renders - before);
    }

    [Fact]
    public void LiveMode_BackwardSeek_ReplaysAsNormal_AlsoInsideGroups()
    {
        EffectJson.Register<CountingInGroup>("test.countingInGroup");
        var show = new Show();
        show.Groups.Add(new GroupDefinition
        {
            Id = "g", Length = 1000,
            Content = Kit.Timeline(
                Kit.Track(0, Kit.Clip(new CountingInGroup(), duration: 1000)),
                Kit.Track(1, Kit.Clip(new Gravity().With(("lifetime", 2f)), duration: 1000))),
        });
        var counter = new Counting();
        var t = Kit.Timeline(
            Kit.Track(0, Kit.Clip(counter, duration: 1000)),
            Kit.Track(1, Kit.Clip(new GroupInstanceEffect { DefinitionId = "g" }, duration: 1000)));
        var g = Kit.Line();
        var r = new ShowRenderer(show, g) { LiveMode = true };
        r.At(t, 0, g);
        r.At(t, 500, g);

        int before = counter.Renders, beforeInGroup = CountingInGroup.Renders;
        r.At(t, 100, g); // the user drags the playhead back
        Assert.InRange(counter.Renders - before, 30, 40); // the catch-up margin; nothing out here remembers more
        // In the group: about 2 s of memory plus the margins.
        Assert.InRange(CountingInGroup.Renders - beforeInGroup, 2 * 60, 4 * 60);

        // Switching to another timeline replays too.
        var other = Kit.Timeline(Kit.Track(0, Kit.Clip(new GroupInstanceEffect { DefinitionId = "g" }, duration: 1000)));
        beforeInGroup = CountingInGroup.Renders;
        r.At(other, 300, g);
        Assert.InRange(CountingInGroup.Renders - beforeInGroup, 2 * 60, 4 * 60);
    }

    [Fact]
    public void LiveMode_Off_ForwardJumpReplaysTheMemoryHorizon()
    {
        var counter = new Counting();
        var t = Kit.Timeline(
            Kit.Track(0, Kit.Clip(counter, duration: 1000)),
            Kit.Track(1, Kit.Clip(new Gravity().With(("lifetime", 2f)), duration: 1000)));
        var g = Kit.Line();
        var r = new ShowRenderer(new Show(), g);
        r.At(t, 0, g);

        int before = counter.Renders;
        r.At(t, 500, g);
        Assert.InRange(counter.Renders - before, 2 * 60, 4 * 60); // about 2 s of memory plus the catch-up margin, not 500 s
    }

    [Fact]
    public void Nearest_MatchesBruteForce()
    {
        foreach (var g in new[] { CatalogTests.Cone(), Kit.Line() })
        {
            var random = new Random(7);
            for (int n = 0; n < 2000; n++)
            {
                // Points inside, on and well outside the LED cloud; every 10th sits exactly on an LED.
                var p = new Vector3(random.NextSingle() * 3f - 1.5f, random.NextSingle() * 4f - 1f, random.NextSingle() * 3f - 1.5f);
                if (n % 10 == 0) p = g.Position[random.Next(g.Count)];

                int expected = 0;
                float best = float.MaxValue;
                for (int i = 0; i < g.Count; i++)
                {
                    float d = Vector3.DistanceSquared(g.Position[i], p);
                    if (d < best) (best, expected) = (d, i);
                }
                Assert.Equal(expected, g.Nearest(p));
            }
        }
    }

    [Theory, InlineData("decay = 1"), InlineData("decay = formula 0.5 + 0*t")]
    public void Seeking_deep_into_a_clip_that_never_forgets_is_bounded(string decay)
    {
        var inst = new Installation();
        for (int i = 0; i < 1000; i++)
            inst.Leds.Add(new Led { Ref = new LedRef("a", i), Position = new Vector3(i % 10 * 0.1f, i / 10 * 0.02f, 0) });
        var g = LedGeometry.From(inst);
        var trail = new Trail();
        trail.Params["decay"] = decay == "decay = 1" ? new ConstantParam(1f) : new ExpressionParam("0.5 + 0*t");
        Assert.Equal(double.PositiveInfinity, trail.GetMemorySeconds());
        var tl = Kit.Timeline(
            Kit.Track(1, Kit.Clip(Kit.Solid(Kit.Red), duration: 3600)),
            Kit.Track(2, Kit.Clip(trail, duration: 3600)));
        var r = new ShowRenderer(new Show(), g);
        r.At(tl, 0, g);

        var watch = Stopwatch.StartNew();
        var frame = r.At(tl, 3000, g);
        watch.Stop();

        Assert.All(frame, c => Assert.Equal(1f, c.R, 1e-3f));
        // The plan's bound, kept: beside the rest of the project (a Debug build) this took 294 to 341 ms in three runs,
        // 23 s before the fix. Should it prove flaky, the rule is 4 x the median measured that way.
        Assert.True(watch.ElapsedMilliseconds < 500, $"Seek took {watch.ElapsedMilliseconds} ms.");
    }
}
