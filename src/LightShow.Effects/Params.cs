using System.Text.Json.Serialization;

namespace LightShow.Effects;

/// <summary>An effect parameter that may change over time or follow the music.</summary>
[JsonPolymorphic]
[JsonDerivedType(typeof(ConstantParam), "constant")]
[JsonDerivedType(typeof(KeyframeParam), "keyframe")]
[JsonDerivedType(typeof(MusicParam), "music")]
[JsonDerivedType(typeof(ExpressionParam), "expression")]
public abstract record ParamValue
{
    /// <param name="localTime">Seconds since the owning effect started.</param>
    public abstract float Eval(EffectContext c, double localTime);
}

public sealed record ConstantParam(float Value) : ParamValue
{
    public override float Eval(EffectContext c, double localTime) => Value;
}

/// <summary>How a value gets from one key to the next.</summary>
public enum Easing
{
    Linear,
    /// <summary>Hard cut: the value stays until the next key's time, then jumps.</summary>
    Hold,
    EaseIn,
    EaseOut,
    EaseInOut,
}

/// <summary>The curves behind <see cref="Easing"/>. The ease curves are the CSS cubic-bezier presets:
/// ease-in (0.42, 0, 1, 1), ease-out (0, 0, 0.58, 1), ease-in-out (0.42, 0, 0.58, 1).</summary>
public static class EasingCurve
{
    /// <summary>Share of the way done (0..1) when the share <paramref name="u"/> of the time has passed. <paramref name="u"/> is
    /// clamped to 0..1 (not a number counts as 0); the result is exactly 0 at 0 and 1 at 1 and never decreases in between.</summary>
    public static float Apply(Easing e, float u)
    {
        if (!(u > 0f)) return 0f;
        if (u >= 1f) return 1f;
        return e switch
        {
            Easing.Hold => 0f,
            Easing.EaseIn => Bezier(0.42, 0, 1, 1, u),
            Easing.EaseOut => Bezier(0, 0, 0.58, 1, u),
            Easing.EaseInOut => Bezier(0.42, 0, 0.58, 1, u),
            _ => u,
        };
    }

    /// <summary>y at <paramref name="x"/> on the cubic Bezier (0,0) (x1,y1) (x2,y2) (1,1), with x1 and x2 in 0..1 so x only grows along the curve.</summary>
    private static float Bezier(double x1, double y1, double x2, double y2, double x)
    {
        double cx = 3 * x1, bx = 3 * (x2 - x1) - cx, ax = 1 - cx - bx;
        double cy = 3 * y1, by = 3 * (y2 - y1) - cy, ay = 1 - cy - by;
        double X(double s) => ((ax * s + bx) * s + cx) * s;

        // Newton from s = x; where the curve is too flat for that (or it has not settled), bisection, which always does.
        double s = x;
        bool found = false;
        for (int i = 0; i < 8 && !found; i++)
        {
            double error = X(s) - x, slope = (3 * ax * s + 2 * bx) * s + cx;
            if (Math.Abs(error) < 1e-9) found = true;
            else if (Math.Abs(slope) < 1e-6) break;
            else s = Math.Clamp(s - error / slope, 0, 1);
        }
        if (!found)
        {
            double lo = 0, hi = 1;
            for (int i = 0; i < 40; i++)
            {
                s = (lo + hi) / 2;
                if (X(s) < x) lo = s; else hi = s;
            }
        }
        return (float)Math.Clamp(((ay * s + by) * s + cy) * s, 0, 1);
    }
}

/// <param name="Easing">Shapes the way from this key to the next one; it does nothing on the last key.</param>
public sealed record Keyframe(double Time, float Value, Easing Easing = Easing.Linear);

/// <summary>Interpolation between keys (in local time), each stretch shaped by the <see cref="Keyframe.Easing"/> of the key it
/// starts from (linear unless set); holds the first/last value outside the keys.
/// The keys are kept sorted by <see cref="Keyframe.Time"/> whatever order they are given or loaded in. Two keys at the same
/// time make a step: the earlier one (in the given order) ends the ramp before it, the later one applies from that time on.
/// Keys whose time or value is not a finite number are dropped, so the result is never NaN.</summary>
/// <param name="Length">The keys stretch with the clip: their times are meant for a clip of this many seconds, and play
/// slower or faster in a longer or shorter one. Null, or where nothing has a length (a scene): seconds as they are.</param>
public sealed record KeyframeParam(IReadOnlyList<Keyframe> Keys,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Length = null) : ParamValue
{
    public IReadOnlyList<Keyframe> Keys { get; init => field = Sorted(value); } = Sorted(Keys);

    // OrderBy is stable: keys at the same time keep their order.
    private static Keyframe[] Sorted(IReadOnlyList<Keyframe>? keys) =>
        [.. (keys ?? []).Where(k => k != null && double.IsFinite(k.Time) && float.IsFinite(k.Value)).OrderBy(k => k.Time)];

    public override float Eval(EffectContext c, double localTime)
    {
        if (Keys.Count == 0) return 0f;
        if (Length is > 0 and < double.PositiveInfinity and var made && c.Length > 0) localTime *= made / c.Length;
        if (localTime < Keys[0].Time) return Keys[0].Value;
        for (int i = 1; i < Keys.Count; i++)
        {
            var (a, b) = (Keys[i - 1], Keys[i]);
            if (localTime < b.Time) // so b.Time > a.Time: a step (equal times) is never divided by
                return a.Value + (b.Value - a.Value) * EasingCurve.Apply(a.Easing, (float)((localTime - a.Time) / (b.Time - a.Time)));
        }
        return Keys[^1].Value;
    }
}

/// <summary>A formula (see <see cref="ExpressionCompiler"/>) over <c>t</c>, the seconds since the owning effect started, and the
/// music values <c>bass</c>, <c>mid</c>, <c>treble</c>, <c>level</c> and <c>beat</c>. The per-LED variables are 0 here.
/// A malformed formula is kept as written, reported in <see cref="Error"/> and gives 0, as does a result that is not a
/// finite number: evaluating never throws. Inside a designed effect (<see cref="EffectContext.Design"/>) the formula also
/// reads the effect's parameters by name. Two of these are equal when their formulas are.</summary>
public sealed record ExpressionParam : ParamValue
{
    private static readonly Func<ExprVars, float> Broken = _ => 0f;

    private sealed record Program(Func<ExprVars, float> Fn, string? Error, ParamScope? Scope);

    // Compiled on first use and again when it is used with another scope. One reference, so another thread sees either
    // nothing or a finished program; two threads racing here compile the same thing twice.
    private Program? _compiled;

    public ExpressionParam(string Expression) => this.Expression = Expression;

    public string Expression
    {
        get;
        init { field = value ?? ""; _compiled = null; } // a copy made with "with" compiles its own formula
    }

    /// <summary>What is wrong with <see cref="Expression"/> outside a designed effect, or null if it compiles there.</summary>
    [JsonIgnore]
    public string? Error => ErrorIn(null);

    /// <summary>What is wrong with <see cref="Expression"/> among the parameters of a designed effect (null: outside one),
    /// or null if it compiles.</summary>
    public string? ErrorIn(ParamScope? scope) => Compiled(scope).Error;

    private Program Compiled(ParamScope? scope)
    {
        var p = _compiled;
        if (p == null || !ReferenceEquals(p.Scope, scope))
        {
            _compiled = p = ExpressionCompiler.TryCompile(Expression, scope, out var fn, out string? error)
                ? new Program(fn!, null, scope)
                : new Program(Broken, error, scope);
        }
        return p;
    }

    public override float Eval(EffectContext c, double localTime)
    {
        var m = c.Music;
        float v = Compiled(c.Design?.Scope).Fn(new ExprVars
        {
            t = (float)localTime, bass = m.Bass, mid = m.Mid, treble = m.Treble, level = m.Level, beat = m.BeatPulse, Slots = c.Design?.Slots,
        });
        return float.IsFinite(v) ? v : 0f;
    }

    public bool Equals(ExpressionParam? other) => other is not null && Expression == other.Expression;
    public override int GetHashCode() => Expression.GetHashCode();
}

/// <summary>Min + (Max - Min) * music input.</summary>
public sealed record MusicParam(MusicInput Input, float Min, float Max) : ParamValue
{
    public override float Eval(EffectContext c, double localTime) => Min + (Max - Min) * c.Music.Get(Input);
}
