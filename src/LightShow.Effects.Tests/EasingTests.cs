using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

/// <summary>Keyframe easing, expression parameters and the centers that became parameters.</summary>
public class EasingTests
{
    private static readonly EffectContext C = new() { Geometry = CatalogTests.Cone() };
    private static readonly Easing[] All = Enum.GetValues<Easing>();

    [Fact]
    public void Curves_AreExactAtTheEnds_AndNeverGoBack()
    {
        foreach (var e in All)
        {
            Assert.Equal(0f, EasingCurve.Apply(e, 0f));
            Assert.Equal(1f, EasingCurve.Apply(e, 1f));
            Assert.Equal(0f, EasingCurve.Apply(e, -3f));
            Assert.Equal(1f, EasingCurve.Apply(e, 7f));
            Assert.Equal(0f, EasingCurve.Apply(e, float.NaN));
            float last = 0f;
            for (int i = 0; i <= 1000; i++)
            {
                float v = EasingCurve.Apply(e, i / 1000f);
                Assert.InRange(v, last, 1f);
                last = v;
            }
        }
    }

    [Fact]
    public void Curves_HaveTheirShape()
    {
        Assert.Equal(0.25f, EasingCurve.Apply(Easing.Linear, 0.25f));
        Assert.Equal(0f, EasingCurve.Apply(Easing.Hold, 0.999f));
        Assert.True(EasingCurve.Apply(Easing.EaseIn, 0.5f) < 0.4f);
        Assert.True(EasingCurve.Apply(Easing.EaseOut, 0.5f) > 0.6f);
        Assert.Equal(0.5f, EasingCurve.Apply(Easing.EaseInOut, 0.5f), 1e-4f);
        // CSS ease-in (0.42, 0, 1, 1) at x = 0.5
        Assert.Equal(0.3154f, EasingCurve.Apply(Easing.EaseIn, 0.5f), 1e-3f);
        for (int i = 0; i <= 20; i++)
        {
            float u = i / 20f;
            Assert.Equal(1f - EasingCurve.Apply(Easing.EaseInOut, 1f - u), EasingCurve.Apply(Easing.EaseInOut, u), 1e-4f);
            Assert.Equal(1f - EasingCurve.Apply(Easing.EaseOut, 1f - u), EasingCurve.Apply(Easing.EaseIn, u), 1e-4f);
        }
    }

    [Fact]
    public void Keyframes_UseTheEasingOfTheKeyBefore()
    {
        var p = new KeyframeParam([
            new Keyframe(0, 0f), new Keyframe(1, 10f, Easing.Hold), new Keyframe(2, 20f, Easing.EaseIn),
            new Keyframe(4, 0f, Easing.Hold)]); // Hold on the last key changes nothing
        Assert.Equal(0f, p.Eval(C, -1));
        Assert.Equal(5f, p.Eval(C, 0.5), 1e-4f);
        Assert.Equal(10f, p.Eval(C, 1));
        Assert.Equal(10f, p.Eval(C, 1.99));
        Assert.Equal(20f, p.Eval(C, 2));
        Assert.Equal(20f - 20f * EasingCurve.Apply(Easing.EaseIn, 0.5f), p.Eval(C, 3), 1e-4f);
        Assert.True(p.Eval(C, 3) > 10f); // ease in: still slow halfway
        Assert.Equal(0f, p.Eval(C, 4));
        Assert.Equal(0f, p.Eval(C, 9));
    }

    [Fact]
    public void Keyframes_WithoutEasingInOldJson_AreLinear_AndEasingRoundTrips()
    {
        var old = JsonSerializer.Deserialize<ParamValue>(
            """{"$type":"keyframe","Keys":[{"Time":0,"Value":0},{"Time":2,"Value":1}]}""", EffectJson.Options)!;
        Assert.Equal([new Keyframe(0, 0f), new Keyframe(2, 1f)], Assert.IsType<KeyframeParam>(old).Keys);
        Assert.Equal(Easing.Linear, ((KeyframeParam)old).Keys[0].Easing);
        Assert.Equal(0.5f, old.Eval(C, 1));

        ParamValue eased = new KeyframeParam([new Keyframe(0, 0f, Easing.EaseInOut), new Keyframe(2, 1f, Easing.Hold)]);
        string json = JsonSerializer.Serialize(eased, EffectJson.Options);
        Assert.Contains("\"EaseInOut\"", json);
        var back = Assert.IsType<KeyframeParam>(JsonSerializer.Deserialize<ParamValue>(json, EffectJson.Options));
        Assert.Equal(((KeyframeParam)eased).Keys, back.Keys);
    }

    [Fact]
    public void ExpressionParam_FollowsTimeAndMusic()
    {
        var wave = new ExpressionParam("0.5 + 0.5*sin(t)");
        Assert.Null(wave.Error);
        Assert.Equal(1f, wave.Eval(C, Math.PI / 2), 1e-5f);
        Assert.Equal(0.5f, wave.Eval(C, 0), 1e-5f);

        var music = new EffectContext { Geometry = C.Geometry, Music = new MusicFrame(0.1f, 0.2f, 0.3f, 0.4f, 0.5f, false, false) };
        Assert.Equal(0.1f, new ExpressionParam("bass").Eval(music, 0));
        Assert.Equal(0.2f + 0.3f + 0.4f + 0.5f, new ExpressionParam("mid + treble + level + beat").Eval(music, 0), 1e-5f);
        Assert.Equal(0f, new ExpressionParam("x + y + z + r + a + h + i + b").Eval(music, 3)); // per-LED variables are 0
    }

    [Fact]
    public void ExpressionParam_BadFormula_IsZeroWithAnError_NeverThrows()
    {
        foreach (string? bad in new[] { "x+", "nope * 2", "", null, new string('1', 5000) })
        {
            var p = new ExpressionParam(bad!);
            Assert.False(string.IsNullOrEmpty(p.Error));
            Assert.Equal(0f, p.Eval(C, 1));
        }
        Assert.Equal(0f, new ExpressionParam("1/0").Eval(C, 1)); // not a finite number
        Assert.Null(new ExpressionParam("1/0").Error);
        Assert.Equal(0f, new ExpressionParam("sqrt(0-1)").Eval(C, 1));
    }

    [Fact]
    public void ExpressionParam_FirstUseFromManyThreads_NeverSeesAHalfBuiltFormula()
    {
        for (int round = 0; round < 200; round++)
        {
            var good = new ExpressionParam("t + 1");
            var bad = new ExpressionParam("t +");
            Parallel.For(0, 8, i =>
            {
                if (i % 2 == 0) Assert.Null(good.Error);
                Assert.Equal(3f, good.Eval(C, 2));
                Assert.Equal(0f, bad.Eval(C, 2));
                Assert.NotNull(bad.Error);
            });
        }
    }

    [Fact]
    public void ExpressionParam_RoundTripsAndComparesByFormula()
    {
        ParamValue p = new ExpressionParam("t * 2");
        _ = p.Eval(C, 1); // compiled
        string json = JsonSerializer.Serialize(p, EffectJson.Options);
        Assert.Equal("""{"$type":"expression","Expression":"t * 2"}""", json);
        var back = JsonSerializer.Deserialize<ParamValue>(json, EffectJson.Options)!;
        Assert.Equal(p, back);
        Assert.Equal(4f, back.Eval(C, 2));

        var changed = (ExpressionParam)p with { Expression = "t +" };
        Assert.NotNull(changed.Error); // the copy compiles its own formula
        Assert.NotEqual(p, changed);

        var sphere = new SphereEffect();
        sphere.Params["x"] = p;
        var loaded = JsonSerializer.Deserialize<Effect>(JsonSerializer.Serialize<Effect>(sphere, EffectJson.Options), EffectJson.Options)!;
        Assert.Equal(p, loaded.Params["x"]);
    }

    [Theory]
    [InlineData("spherePulse", 0.5f, 0.5f, 0.5f)]
    [InlineData("ripples", 0.5f, 1f, 0.5f)]
    [InlineData("beatBurst", 0.5f, 0.5f, 0.5f)]
    public void Center_IsParams_AndOldJsonKeepsItsCenter(string type, float x, float y, float z)
    {
        static Vector3 Xyz(Effect e) => new(((ConstantParam)e.Params["x"]).Value, ((ConstantParam)e.Params["y"]).Value, ((ConstantParam)e.Params["z"]).Value);

        var fresh = EffectRegistry.All.Single(i => i.TypeName == type).Create();
        Assert.Equal(new Vector3(x, y, z), Xyz(fresh));

        foreach (string json in new[]
        {
            """{"$type":"TYPE","Center":{"X":0.1,"Y":0.2,"Z":0.3},"PaletteName":"Ice","Params":{"width":{"$type":"constant","Value":0.3}}}""",
            """{"$type":"TYPE","Params":{"width":{"$type":"constant","Value":0.3}},"Center":{"X":0.1,"Y":0.2,"Z":0.3}}""",
        })
        {
            var old = JsonSerializer.Deserialize<Effect>(json.Replace("TYPE", type), EffectJson.Options)!;
            Assert.Equal(new Vector3(0.1f, 0.2f, 0.3f), Xyz(old));
            Assert.Equal(new ConstantParam(0.3f), old.Params["width"]);
            string saved = JsonSerializer.Serialize(old, EffectJson.Options);
            Assert.DoesNotContain("Center", saved);
            Assert.Equal(new Vector3(0.1f, 0.2f, 0.3f), Xyz(JsonSerializer.Deserialize<Effect>(saved, EffectJson.Options)!));
        }
    }

    [Fact]
    public void Center_Moved_ChangesThePicture()
    {
        static Rgba[] Frame(Effect e)
        {
            var c = new EffectContext { Geometry = CatalogTests.Cone(), Time = 0.7, Music = MusicFrame.Silent with { BeatPulse = 0.5f } };
            var output = new Rgba[c.Geometry.Count];
            e.Render(c, 0.7, new Rgb[c.Geometry.Count], output);
            return output;
        }

        foreach (var make in new Func<Effect>[] { () => new SpherePulse(), () => new Ripples(), () => new BeatBurst() })
        {
            var moved = make();
            moved.Params["y"] = new ExpressionParam("0.1 + 0*t");
            Assert.NotEqual(Frame(make()), Frame(moved));

            // The old Center setter still works for code and for old files.
            dynamic viaCenter = make();
            viaCenter.Center = new Vector3(0.5f, 0.1f, 0.5f);
            dynamic sameY = make();
            sameY.Params["y"] = new ConstantParam(0.1f);
            sameY.Params["x"] = new ConstantParam(0.5f);
            sameY.Params["z"] = new ConstantParam(0.5f);
            Assert.Equal(Frame((Effect)sameY), Frame((Effect)viaCenter));
        }
    }
}
