using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class BallsTests
{
    private static readonly LedGeometry G = CatalogTests.Cone();
    private static readonly Vector3 Middle = (G.Min + G.Max) / 2f; // meters
    private static readonly Rgb Red = new(1, 0, 0), Blue = new(0, 0, 1);

    private static void Set(Balls b, int k, Vector3 center, float radius, float inner = 0f, float softness = 0f, float brightness = 1f)
    {
        foreach (var (name, value) in new[] { ("x", center.X), ("y", center.Y), ("z", center.Z), ("radius", radius), ("inner", inner), ("softness", softness), ("brightness", brightness) })
            b.Params[$"{k}.{name}"] = new ConstantParam(value);
    }

    private static Rgba[] Render(Effect e, double time = 0)
    {
        var output = new Rgba[G.Count];
        e.Render(new EffectContext { Geometry = G, Time = time }, time, new Rgb[G.Count], output);
        return output;
    }

    private static float Dist(int i, Vector3 from) => Vector3.Distance(G.Position[i], from);
    private static int[] Where(Func<int, bool> pick) => [.. Enumerable.Range(0, G.Count).Where(pick)];

    [Fact]
    public void Defaults_OneWhiteBallInTheMiddle()
    {
        var b = new Balls();
        Assert.Equal([Rgb.White], b.Colors);
        Assert.Equal(CoordinateUnit.Percent, b.Unit);
        Assert.Equal(7, b.Params.Count);
        foreach (var (name, value) in new[] { ("x", .5f), ("y", .5f), ("z", .5f), ("radius", .2f), ("inner", 0f), ("softness", .2f), ("brightness", 1f) })
            Assert.Equal(new ConstantParam(value), b.Params[$"1.{name}"]);
        Assert.Equal(Balls.ParamNames.Order(), b.Params.Keys.Select(k => k[2..]).Order());
    }

    [Fact]
    public void OneBall_LightsOnlyInsideItsRadius_LikeASphere()
    {
        var b = new Balls { Unit = CoordinateUnit.Meters, Colors = [Red] };
        Set(b, 1, Middle, 0.3f);
        var px = Render(b);
        var inside = Where(i => Dist(i, Middle) <= 0.3f);
        Assert.InRange(inside.Length, 1, G.Count - 1);
        Assert.Equal(inside, Where(i => px[i].A > 0f));
        Assert.All(inside, i => Assert.Equal(new Rgba(1, 0, 0, 1), px[i]));

        // Same picture as Sphere, soft edge and percent included.
        var soft = new Balls { Colors = [Red] };
        Set(soft, 1, new Vector3(0.5f, 0.4f, 0.5f), 0.3f, softness: 0.5f);
        var sphere = new SphereEffect { Color = Red };
        foreach (var (name, value) in new[] { ("x", .5f), ("y", .4f), ("z", .5f), ("radius", .3f), ("softness", .5f) }) sphere.Params[name] = new ConstantParam(value);
        var (a, s) = (Render(soft), Render(sphere));
        for (int i = 0; i < G.Count; i++)
        {
            Assert.Equal(s[i].A, a[i].A, 1e-5f);
            if (s[i].A > 0f) Assert.Equal((s[i].R, s[i].G, s[i].B), (a[i].R, a[i].G, a[i].B));
        }
    }

    [Fact]
    public void Inner_LeavesTheMiddleDark()
    {
        var b = new Balls { Unit = CoordinateUnit.Meters };
        Set(b, 1, Middle, 0.5f, inner: 0.25f);
        var px = Render(b);
        var ring = Where(i => Dist(i, Middle) is > 0.25f and <= 0.5f);
        var hole = Where(i => Dist(i, Middle) < 0.25f);
        Assert.NotEmpty(ring);
        Assert.NotEmpty(hole);
        Assert.Equal(ring, Where(i => px[i].A > 0f));

        // Soft: fully dark in the core of the hole, fading in toward its rim; a tiny hole changes almost nothing.
        Set(b, 1, Middle, 0.5f, inner: 0.25f, softness: 0.4f);
        px = Render(b);
        Assert.All(Where(i => Dist(i, Middle) <= 0.25f * 0.6f), i => Assert.Equal(0f, px[i].A));
        Assert.Contains(hole, i => px[i].A is > 0f and < 1f);
        Set(b, 1, Middle, 0.5f, inner: 0f, softness: 0.4f);
        var solid = Render(b);
        Set(b, 1, Middle, 0.5f, inner: 1e-4f, softness: 0.4f);
        Assert.Equal(solid, Render(b));
    }

    [Fact]
    public void Overlap_TakesTheBrightestPerChannel()
    {
        var b = new Balls { Unit = CoordinateUnit.Meters, Colors = [Red] };
        Assert.Equal(2, b.AddBall(Blue));
        Vector3 left = G.Position[150], right = G.Position[190]; // on the cone itself: its middle is hollow
        Set(b, 1, left, 0.3f);
        Set(b, 2, right, 0.3f, brightness: 0.5f);
        var px = Render(b);
        var both = Where(i => Dist(i, left) <= 0.3f && Dist(i, right) <= 0.3f);
        var onlyBlue = Where(i => Dist(i, left) > 0.3f && Dist(i, right) <= 0.3f);
        Assert.NotEmpty(both);
        Assert.NotEmpty(onlyBlue);
        // Shown on black the LED is color × alpha: red 1 and blue 0.5 where they overlap.
        Assert.All(both, i => Assert.Equal((1f, 0f, 0.5f), (px[i].R * px[i].A, px[i].G * px[i].A, px[i].B * px[i].A)));
        Assert.All(onlyBlue, i => Assert.Equal(new Rgba(0, 0, 1, 0.5f), px[i]));
        Assert.All(px, p => Assert.True(float.IsFinite(p.R + p.G + p.B + p.A) && p.A is >= 0f and <= 1f));
    }

    [Fact]
    public void AddBall_PlacesItVisibly_RemoveBall_RenumbersTheRest()
    {
        var b = new Balls();
        Assert.Equal(2, b.AddBall(Red));
        Assert.Equal(3, b.AddBall(Blue));
        Assert.Equal([Rgb.White, Red, Blue], b.Colors);
        Assert.Equal(21, b.Params.Count);
        Assert.Equal(0.3f + 0.2f * 2, ((ConstantParam)b.Params["2.x"]).Value, 1e-6f);
        Assert.Equal(0.3f, ((ConstantParam)b.Params["3.x"]).Value, 1e-6f);
        Assert.Equal(new ConstantParam(0.2f), b.Params["3.radius"]);

        var moving = new KeyframeParam([new Keyframe(0, 0f, Easing.EaseOut), new Keyframe(1, 1f)]);
        b.Params["2.y"] = moving;
        b.Params["3.radius"] = new ConstantParam(0.07f);
        b.RemoveBall(1);
        Assert.Equal([Red, Blue], b.Colors);
        Assert.Equal(14, b.Params.Count);
        Assert.Same(moving, b.Params["1.y"]);
        Assert.Equal(new ConstantParam(0.07f), b.Params["2.radius"]);
        Assert.DoesNotContain(b.Params.Keys, k => k.StartsWith('3'));

        b.RemoveBall(0);
        b.RemoveBall(3); // no such ball: nothing happens
        Assert.Equal(14, b.Params.Count);
        b.RemoveBall(2);
        b.RemoveBall(1);
        Assert.Empty(b.Colors);
        Assert.Empty(b.Params);
        Assert.All(Render(b), p => Assert.Equal(default, p));
        Assert.Equal(1, b.AddBall(Red));
        Assert.Equal(new ConstantParam(0.5f), b.Params["1.x"]);
    }

    [Fact]
    public void Moves_WithKeyframesAndFormulas_AndSurvivesBadValues()
    {
        var b = new Balls { Colors = [Red] };
        b.Params["1.y"] = new KeyframeParam([new Keyframe(0, 0.1f, Easing.EaseInOut), new Keyframe(2, 0.9f)]);
        b.Params["1.radius"] = new ExpressionParam("0.2 + 0.1*sin(t)");
        Assert.NotEqual(Render(b, 0), Render(b, 2));

        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, -1f })
            foreach (string name in Balls.ParamNames)
            {
                var broken = new Balls();
                broken.AddBall(Blue);
                broken.Params[$"1.{name}"] = new ConstantParam(bad);
                Assert.All(Render(broken), p => Assert.True(float.IsFinite(p.R + p.G + p.B + p.A) && p.A is >= 0f and <= 1f));
            }

        // More colors than parameters (a hand-edited file): the extra ball is skipped.
        var extra = new Balls { Colors = [Red, Blue] };
        Assert.Equal(Render(new Balls { Colors = [Red] }), Render(extra));
    }

    [Fact]
    public void LoadedFile_DecidesHowManyBallsThereAre()
    {
        static Balls Load(string json) => Assert.IsType<Balls>(JsonSerializer.Deserialize<Effect>(json, EffectJson.Options));
        static string Save(Effect e) => JsonSerializer.Serialize(e, EffectJson.Options);

        // No balls: the ball a new instance starts with must not come back, in either property order.
        var none = new Balls();
        none.RemoveBall(1);
        none.Params["extra"] = new ConstantParam(0.25f);
        foreach (string json in new[] { Save(none), """{"$type":"balls","Colors":[],"Params":{}}""", """{"$type":"balls","Params":{},"Colors":[]}""", """{"$type":"balls","Colors":null}""" })
        {
            var back = Load(json);
            Assert.Empty(back.Colors);
            Assert.DoesNotContain(back.Params.Keys, k => k != "extra");
            Assert.DoesNotContain("\"1.", Save(back));
        }
        Assert.Equal(new ConstantParam(0.25f), Load(Save(none)).Params["extra"]); // other parameters stay

        // N colors with N balls' parameters: exactly N balls.
        var three = new Balls { Colors = [Red] };
        three.AddBall(Blue);
        three.AddBall(Rgb.White);
        three.Params["3.radius"] = new ConstantParam(0.07f);
        var loaded = Load(Save(three));
        Assert.Equal([Red, Blue, Rgb.White], loaded.Colors);
        Assert.Equal(three.Params.Keys.Order(), loaded.Params.Keys.Order());
        Assert.Equal(new ConstantParam(0.07f), loaded.Params["3.radius"]);

        // Fewer colors than numbered parameters (a hand-edited file): the parameters of the balls that are not there go.
        string fewer = Save(three).Replace(JsonSerializer.Serialize(three.Colors, EffectJson.Options), JsonSerializer.Serialize(new[] { Red }, EffectJson.Options));
        var one = Load(fewer);
        Assert.Equal([Red], one.Colors);
        Assert.Equal(7, one.Params.Count);
        Assert.All(one.Params.Keys, k => Assert.StartsWith("1.", k));
        Assert.Equal(Save(one), Save(Load(Save(one))));
        Assert.Equal(2, one.AddBall(Blue)); // and the next ball gets a free number
    }

    [Fact]
    public void NoMoreThanMaxBalls_AddedOrLoaded()
    {
        var b = new Balls();
        for (int k = 2; k <= Balls.MaxBalls; k++) Assert.Equal(k, b.AddBall(Red));
        Assert.Equal(-1, b.AddBall(Blue));
        Assert.Equal(Balls.MaxBalls, b.Colors.Count);
        Assert.Equal(Balls.MaxBalls * Balls.ParamNames.Count, b.Params.Count);

        // A file from somewhere else with more: the balls beyond the limit go, colors and parameters.
        var many = new Balls { Colors = [.. Enumerable.Repeat(Blue, Balls.MaxBalls + 6)] };
        many.Params[$"{Balls.MaxBalls + 1}.radius"] = new ConstantParam(0.5f);
        many.Params[$"{Balls.MaxBalls}.radius"] = new ConstantParam(0.07f);
        var loaded = Assert.IsType<Balls>(JsonSerializer.Deserialize<Effect>(JsonSerializer.Serialize<Effect>(many, EffectJson.Options), EffectJson.Options));
        Assert.Equal(Balls.MaxBalls, loaded.Colors.Count);
        Assert.Equal(new ConstantParam(0.07f), loaded.Params[$"{Balls.MaxBalls}.radius"]);
        Assert.DoesNotContain($"{Balls.MaxBalls + 1}.radius", loaded.Params.Keys);
    }

    [Fact]
    public void ManyBalls_RenderFromSeveralThreads()
    {
        var b = new Balls();
        for (int k = 2; k <= 40; k++) b.AddBall(k % 2 == 0 ? Red : Blue);
        var expected = Render(b);
        Parallel.For(0, 8, _ => Assert.Equal(expected, Render(b)));
    }

    [Fact]
    public void RoundTripsThroughJson()
    {
        var b = new Balls { Unit = CoordinateUnit.Meters, Colors = [Red] };
        b.AddBall(Blue);
        b.Params["2.x"] = new KeyframeParam([new Keyframe(0, 0f, Easing.Hold), new Keyframe(1, 1f, Easing.EaseIn)]);
        b.Params["2.inner"] = new ExpressionParam("0.1 * beat");
        string json = JsonSerializer.Serialize<Effect>(b, EffectJson.Options);
        Assert.Contains("\"$type\":\"balls\"", json);
        var back = Assert.IsType<Balls>(JsonSerializer.Deserialize<Effect>(json, EffectJson.Options));
        Assert.Equal((b.Unit, 2), (back.Unit, back.Colors.Count));
        Assert.Equal(b.Colors, back.Colors);
        Assert.Equal(b.Params.Count, back.Params.Count);
        Assert.Equal(((KeyframeParam)b.Params["2.x"]).Keys, ((KeyframeParam)back.Params["2.x"]).Keys);
        Assert.Equal(b.Params["2.inner"], back.Params["2.inner"]);
        Assert.Equal(json, JsonSerializer.Serialize<Effect>(back, EffectJson.Options));
        Assert.Equal(Render(b, 0.5), Render(back, 0.5));

        var info = EffectRegistry.All.Single(i => i.TypeName == "balls");
        Assert.Equal(("Balls", "Shape"), (info.DisplayName, info.Family));
        Assert.IsType<Balls>(info.Create());
    }
}
