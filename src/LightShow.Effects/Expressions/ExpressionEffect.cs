using LightShow.Core;

namespace LightShow.Effects;

public enum ExpressionMode { Rgb, Hsv }

/// <summary>Colors every LED from three user-written expressions (see <see cref="ExpressionCompiler"/> and <see cref="ExprVars"/>).
/// Assigning a malformed expression throws <see cref="FormatException"/>.</summary>
public sealed class ExpressionEffect : Effect
{
    private readonly string[] _source = ["a / (2*pi) + h * 0.5 - t * 0.1", "1", "0.55 + 0.45 * sin(6*h - 2*t)"];
    private readonly Func<ExprVars, float>[] _compiled;

    public ExpressionEffect() => _compiled = [.. _source.Select(ExpressionCompiler.Compile)];

    /// <summary>What the three channels mean: red/green/blue, or hue/saturation/value. All 0..1; hue wraps, the rest is clamped.</summary>
    public ExpressionMode Mode { get; set; } = ExpressionMode.Hsv;
    public string Channel1 { get => _source[0]; set => Set(0, value); }
    public string Channel2 { get => _source[1]; set => Set(1, value); }
    public string Channel3 { get => _source[2]; set => Set(2, value); }

    private void Set(int channel, string expression)
    {
        _compiled[channel] = ExpressionCompiler.Compile(expression);
        _source[channel] = expression;
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var m = c.Music;
        var v = new ExprVars { t = (float)localTime, bass = m.Bass, mid = m.Mid, treble = m.Treble, level = m.Level, beat = m.BeatPulse };
        for (int i = 0; i < g.Count; i++)
        {
            var n = g.Normalized[i];
            (v.x, v.y, v.z, v.r, v.a, v.h, v.i) = (n.X, n.Y, n.Z, g.Radius[i], g.Angle[i], g.Height[i], g.Ref[i].LocalIndex);
            float c1 = Finite(_compiled[0](v)), c2 = Fx.Sat(Finite(_compiled[1](v))), c3 = Fx.Sat(Finite(_compiled[2](v)));
            output[i] = Fx.Px(Mode == ExpressionMode.Hsv ? Rgb.FromHsv(c1, c2, c3) : new Rgb(Fx.Sat(c1), c2, c3), 1f);
        }

        static float Finite(float x) => float.IsFinite(x) ? x : 0f;
    }
}
