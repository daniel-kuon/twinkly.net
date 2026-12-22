using System.Diagnostics;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class ExpressionTests
{
    private static float Eval(string expression, ExprVars v = default) => ExpressionCompiler.Compile(expression)(v);

    [Theory]
    [InlineData("sin(pi/2)", 1f)]
    [InlineData("clamp(-1,0,1)", 0f)]
    [InlineData("1 + 2 * 3", 7f)]
    [InlineData("(1 + 2) * 3", 9f)]
    [InlineData("-2^2", -4f)]
    [InlineData("2^3^2", 512f)]
    [InlineData("2^-1", 0.5f)]
    [InlineData("10 - 4 - 3", 3f)]
    [InlineData("7 % 4", 3f)]
    [InlineData("1.5e1 / 2", 7.5f)]
    [InlineData("1 < 2", 1f)]
    [InlineData("2 <= 1", 0f)]
    [InlineData("1 + 1 == 2", 1f)]
    [InlineData("3 != 3", 0f)]
    [InlineData("(2 > 1) + (2 >= 2)", 2f)]
    [InlineData("cos(0) + tan(0) + abs(-2)", 3f)]
    [InlineData("min(3, 2) + max(3, 2)", 5f)]
    [InlineData("pow(2, 10) + sqrt(16)", 1028f)]
    [InlineData("floor(2.75) + frac(2.75)", 2.75f)]
    [InlineData("mix(10, 20, 0.25)", 12.5f)]
    [InlineData("step(0.5, 0.4) + step(0.5, 0.6)", 1f)]
    [InlineData("smoothstep(0, 2, 1)", 0.5f)]
    [InlineData("atan2(1, 1) * 4 / pi", 1f)]   // (y, x): 45 degrees
    [InlineData("atan2(1, -1) * 4 / pi", 3f)]  // the quadrant counts: 135 degrees
    [InlineData("atan2(-1, 0) * 2 / pi", -1f)] // straight down, no division by zero
    [InlineData("atan2(0, 0)", 0f)]
    [InlineData("hypot(3, 4)", 5f)]
    [InlineData("hypot(-3, 4) + hypot(0, 0)", 5f)]
    [InlineData("frac(hypot(x-0.5, y-0.5)*4 - t)", 0.8284271f)] // the user guide's rings and spiral on a wall, at its corner
    [InlineData("frac(atan2(y-0.5, x-0.5)/(2*pi) + hypot(x-0.5, y-0.5)*3 - t)", 0.7463203f)]
    public void Evaluates(string expression, float expected) => Assert.Equal(expected, Eval(expression), 1e-5f);

    [Fact]
    public void ReadsVariables()
    {
        Assert.Equal(5f, Eval("x*2+y", new ExprVars { x = 1, y = 3 }));
        var v = new ExprVars { x = 1, y = 2, z = 3, r = 4, a = 5, h = 6, t = 7, i = 8, bass = 9, mid = 10, treble = 11, level = 12, beat = 13 };
        Assert.Equal(91f, Eval("x+y+z+r+a+h+t+i+bass+mid+treble+level+beat", v));
    }

    [Fact]
    public void Noise_IsSmoothAndWithinUnitRange()
    {
        var f = ExpressionCompiler.Compile("noise(x, y, z)");
        float min = 1f, max = 0f;
        for (int n = 0; n < 2000; n++)
        {
            var v = new ExprVars { x = n * 0.37f, y = n * 0.11f, z = n * 0.05f };
            float a = f(v);
            min = MathF.Min(min, a);
            max = MathF.Max(max, a);
            Assert.InRange(a, 0f, 1f);
            Assert.InRange(MathF.Abs(f(v with { x = v.x + 0.001f }) - a), 0f, 0.01f);
        }
        Assert.True(max - min > 0.5f);
    }

    [Theory]
    [InlineData("(1+", 3)]
    [InlineData("", 0)]
    [InlineData("1 + * 2", 4)]
    [InlineData("1 2", 2)]
    [InlineData("foo + 1", 0)]
    [InlineData("1 + bar(2)", 4)]
    [InlineData("sin(1, 2)", 0)]
    [InlineData("clamp(1)", 0)]
    [InlineData("1..2", 0)]
    [InlineData("2 $ 3", 2)]
    [InlineData("sin(1", 5)]
    public void BadInput_ThrowsFormatExceptionWithPosition(string expression, int position)
    {
        var e = Assert.Throws<ExpressionException>(() => ExpressionCompiler.Compile(expression));
        Assert.EndsWith($"at position {position}.", e.Message);
    }

    [Fact]
    public void Compiled_Evaluates1000LedsFor30FramesUnder20Ms()
    {
        var f = ExpressionCompiler.Compile("0.5 + 0.5*sin(6*h - 2*t) * smoothstep(0, 1, r) + noise(x*3, y*3 + t, z*3) * (i % 2)");
        var vars = new ExprVars[1000];
        for (int n = 0; n < vars.Length; n++)
            vars[n] = new ExprVars { x = n * 0.001f, y = n * 0.002f, z = n * 0.003f, r = n * 0.001f, h = n * 0.001f, i = n };

        float Pass()
        {
            float sum = 0f;
            for (int frame = 0; frame < 30; frame++)
                for (int n = 0; n < vars.Length; n++)
                    sum += f(vars[n] with { t = frame / 30f });
            return sum;
        }

        for (int warmup = 0; warmup < 20; warmup++) Pass();
        var sw = Stopwatch.StartNew();
        float result = Pass();
        sw.Stop();
        Assert.True(float.IsFinite(result));
        Assert.True(sw.Elapsed.TotalMilliseconds < 20, $"Took {sw.Elapsed.TotalMilliseconds} ms");
    }

    private static Rgba[] Render(ExpressionEffect e, double t = 0, MusicFrame? music = null)
    {
        var c = new EffectContext { Geometry = CatalogTests.Cone(), Music = music ?? MusicFrame.Silent };
        var output = new Rgba[c.Geometry.Count];
        e.Render(c, t, new Rgb[c.Geometry.Count], output);
        return output;
    }

    [Fact]
    public void Effect_RgbMode_FeedsGeometryTimeAndMusic()
    {
        var o = Render(new ExpressionEffect { Mode = ExpressionMode.Rgb, Channel1 = "h", Channel2 = "i / 399", Channel3 = "t * bass" },
            t: 0.5, music: MusicFrame.Silent with { Bass = 0.5f });
        Assert.Equal(new Rgba(0f, 0f, 0.25f, 1f), o[0]);
        Assert.Equal(new Rgba(1f, 1f, 0.25f, 1f), o[^1]);
    }

    [Fact]
    public void Effect_HsvMode_WrapsHueAndClampsTheRest()
    {
        var o = Render(new ExpressionEffect { Mode = ExpressionMode.Hsv, Channel1 = "1 + 1/3", Channel2 = "5", Channel3 = "2" });
        Assert.Equal(0f, o[0].R, 1e-4f);
        Assert.Equal(1f, o[0].G, 1e-4f);
        Assert.Equal(0f, o[0].B, 1e-4f);
    }

    [Fact]
    public void Effect_NonFiniteResult_RendersBlackInsteadOfNaN()
    {
        var o = Render(new ExpressionEffect { Mode = ExpressionMode.Rgb, Channel1 = "1/0", Channel2 = "sqrt(-1)", Channel3 = "0/0" });
        Assert.All(o, px => Assert.Equal(new Rgba(0f, 0f, 0f, 1f), px));
    }

    [Fact]
    public void Effect_BadExpressionInSavedShow_LoadsReportsErrorAndRendersZero()
    {
        EffectRegistry.EnsureRegistered();
        string json = """{"$type":"expression","Mode":"Rgb","Channel1":"(1+","Channel2":"0.5","Channel3":null,"Params":{}}""";
        var e = Assert.IsType<ExpressionEffect>(System.Text.Json.JsonSerializer.Deserialize<Effect>(json, EffectJson.Options));

        Assert.Equal("(1+", e.Channel1);
        Assert.EndsWith("at position 3.", e.Errors[0]);
        Assert.Null(e.Errors[1]);
        Assert.NotNull(e.Errors[2]);
        Assert.All(Render(e), px => Assert.Equal(new Rgba(0f, 0.5f, 0f, 1f), px));

        e.Channel1 = "1";
        Assert.Null(e.Errors[0]);
        Assert.Equal(1f, Render(e)[0].R);
    }

    [Fact]
    public void Base_IsEvaluatedPerLedAndReadByTheChannelsAsB()
    {
        var o = Render(new ExpressionEffect { Mode = ExpressionMode.Rgb, Base = "h * 0.5", Channel1 = "b", Channel2 = "b", Channel3 = "frac(b + 0.25)" });
        Assert.Equal(new Rgba(0f, 0f, 0.25f, 1f), o[0]);
        Assert.Equal(new Rgba(0.5f, 0.5f, 0.75f, 1f), o[^1]);

        // Without a base, and inside the base itself, b is 0.
        Assert.All(Render(new ExpressionEffect { Mode = ExpressionMode.Rgb, Channel1 = "b + 0.5", Channel2 = "b", Channel3 = "b" }),
            px => Assert.Equal(new Rgba(0.5f, 0f, 0f, 1f), px));
        Assert.All(Render(new ExpressionEffect { Mode = ExpressionMode.Rgb, Base = "b + 0.25", Channel1 = "b", Channel2 = "0", Channel3 = "0" }),
            px => Assert.Equal(0.25f, px.R));
    }

    [Fact]
    public void Base_BadOrMissing_IsReportedLikeAChannelAndSurvivesSaving()
    {
        EffectRegistry.EnsureRegistered();
        var options = EffectJson.Options;
        // A show saved before there was a base expression.
        string old = """{"$type":"expression","Mode":"Rgb","Channel1":"b + 0.5","Channel2":"0","Channel3":"0","Params":{}}""";
        var e = Assert.IsType<ExpressionEffect>(System.Text.Json.JsonSerializer.Deserialize<Effect>(old, options));
        Assert.Null(e.Base);
        Assert.Null(e.BaseError);
        Assert.Equal(0.5f, Render(e)[0].R);

        e.Base = "(1 +";
        Assert.EndsWith("at position 4.", e.BaseError);
        Assert.Equal(0.5f, Render(e)[0].R); // a broken base counts as 0
        var again = Assert.IsType<ExpressionEffect>(System.Text.Json.JsonSerializer.Deserialize<Effect>(System.Text.Json.JsonSerializer.Serialize<Effect>(e, options), options));
        Assert.Equal("(1 +", again.Base);
        Assert.NotNull(again.BaseError);

        e.Base = new string('(', 100) + "1" + new string(')', 100); // the limits of a channel apply
        Assert.Contains("nested too deeply", e.BaseError);
        e.Base = "0.25";
        Assert.Null(e.BaseError);
        Assert.Equal(0.75f, Render(e)[0].R);
        e.Base = "  ";
        Assert.Null(e.Base);
        Assert.Null(e.BaseError);
    }

    [Fact]
    public void TryCompile_ReportsInsteadOfThrowing()
    {
        Assert.True(ExpressionCompiler.TryCompile("1 + 1", out var fn, out string? error));
        Assert.Equal(2f, fn!(default));
        Assert.Null(error);

        Assert.False(ExpressionCompiler.TryCompile("1 +", out fn, out error));
        Assert.Null(fn);
        Assert.EndsWith("at position 3.", error);
    }

    [Theory]
    [InlineData("(", ")", 1000)]
    [InlineData("-", "", 1000)]
    [InlineData("2^", "", 1000)]
    [InlineData("sin(", ")", 800)]
    [InlineData("(", ")", 10_000)]
    [InlineData("-", "", 10_000)]
    public void HostileNesting_ThrowsFormatExceptionInsteadOfOverflowingTheStack(string open, string close, int levels)
    {
        string expression = string.Concat(Enumerable.Repeat(open, levels)) + "1" + string.Concat(Enumerable.Repeat(close, levels));
        Assert.Throws<ExpressionException>(() => ExpressionCompiler.Compile(expression));
        Assert.False(ExpressionCompiler.TryCompile(expression, out _, out _));
    }

    [Fact]
    public void NestingAndLength_WithinLimits_Compile()
    {
        string nested = new string('(', 50) + "1" + new string(')', 50);
        Assert.Equal(1f, Eval(nested));
        Assert.Equal(-1f, Eval(new string('-', 51) + "1"));
        string longest = string.Join("+", Enumerable.Repeat("1", 2048)); // 4095 characters
        Assert.Equal(2048f, Eval(longest));
        Assert.Throws<ExpressionException>(() => ExpressionCompiler.Compile(longest + "+1"));
    }
}
