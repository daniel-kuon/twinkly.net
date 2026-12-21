using System.Text.Json.Serialization;
using LightShow.Core;

namespace LightShow.Effects;

public enum ExpressionMode { Rgb, Hsv }

/// <summary>Colors every LED from three user-written expressions (see <see cref="ExpressionCompiler"/> and <see cref="ExprVars"/>).
/// An optional <see cref="Base"/> expression is evaluated first for every LED; the channels read its value as <c>b</c>,
/// e.g. to share one brightness or to shift one pattern per channel.
/// A malformed expression is kept as written, reported in <see cref="Errors"/> (or <see cref="BaseError"/>) and renders
/// as 0, so a show containing one still loads.</summary>
public sealed class ExpressionEffect : Effect
{
    private static readonly Func<ExprVars, float> Broken = _ => 0f;

    private readonly string[] _source = new string[3];
    private readonly Func<ExprVars, float>[] _compiled = new Func<ExprVars, float>[3];
    private readonly string?[] _errors = new string?[3];
    private Func<ExprVars, float>? _base;

    public ExpressionEffect()
    {
        Channel1 = "a / (2*pi) + h * 0.5 - t * 0.1";
        Channel2 = "1";
        Channel3 = "0.55 + 0.45 * sin(6*h - 2*t)";
    }

    /// <summary>What the three channels mean: red/green/blue, or hue/saturation/value. All 0..1; hue wraps, the rest is clamped.</summary>
    public ExpressionMode Mode { get; set; } = ExpressionMode.Hsv;
    public string Channel1 { get => _source[0]; set => Set(0, value); }
    public string Channel2 { get => _source[1]; set => Set(1, value); }
    public string Channel3 { get => _source[2]; set => Set(2, value); }

    /// <summary>The expression whose value the channels read as <c>b</c>; null or blank for none (<c>b</c> is then 0).
    /// Inside the base expression itself <c>b</c> is 0.</summary>
    public string? Base
    {
        get;
        set
        {
            field = string.IsNullOrWhiteSpace(value) ? null : value;
            string? error = null;
            _base = field == null ? null : ExpressionCompiler.TryCompile(field, out var fn, out error) ? fn : Broken;
            BaseError = error;
        }
    }

    /// <summary>What is wrong with <see cref="Base"/>, or null if it compiled or there is none.</summary>
    [JsonIgnore]
    public string? BaseError { get; private set; }

    /// <summary>Per channel (index 0..2): what is wrong with its expression, or null if it compiled.</summary>
    [JsonIgnore]
    public IReadOnlyList<string?> Errors => _errors;

    private void Set(int channel, string? expression)
    {
        _source[channel] = expression ?? "";
        _compiled[channel] = ExpressionCompiler.TryCompile(expression, out var fn, out _errors[channel]) ? fn! : Broken;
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
            v.b = 0f;
            if (_base != null) v.b = Finite(_base(v));
            float c1 = Finite(_compiled[0](v)), c2 = Fx.Sat(Finite(_compiled[1](v))), c3 = Fx.Sat(Finite(_compiled[2](v)));
            output[i] = Fx.Px(Mode == ExpressionMode.Hsv ? Rgb.FromHsv(c1, c2, c3) : new Rgb(Fx.Sat(c1), c2, c3), 1f);
        }

        static float Finite(float x) => float.IsFinite(x) ? x : 0f;
    }
}
