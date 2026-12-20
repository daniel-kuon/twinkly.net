using System.Text.Json.Serialization;

namespace LightShow.Effects;

/// <summary>An effect parameter that may change over time or follow the music.</summary>
[JsonPolymorphic]
[JsonDerivedType(typeof(ConstantParam), "constant")]
[JsonDerivedType(typeof(KeyframeParam), "keyframe")]
[JsonDerivedType(typeof(MusicParam), "music")]
public abstract record ParamValue
{
    /// <param name="localTime">Seconds since the owning effect started.</param>
    public abstract float Eval(EffectContext c, double localTime);
}

public sealed record ConstantParam(float Value) : ParamValue
{
    public override float Eval(EffectContext c, double localTime) => Value;
}

public sealed record Keyframe(double Time, float Value);

/// <summary>Linear interpolation between keys (in local time); holds the first/last value outside them.
/// The keys are kept sorted by <see cref="Keyframe.Time"/> whatever order they are given or loaded in. Two keys at the same
/// time make a step: the earlier one (in the given order) ends the ramp before it, the later one applies from that time on.
/// Keys whose time or value is not a finite number are dropped, so the result is never NaN.</summary>
public sealed record KeyframeParam(IReadOnlyList<Keyframe> Keys) : ParamValue
{
    public IReadOnlyList<Keyframe> Keys { get; init => field = Sorted(value); } = Sorted(Keys);

    // OrderBy is stable: keys at the same time keep their order.
    private static Keyframe[] Sorted(IReadOnlyList<Keyframe>? keys) =>
        [.. (keys ?? []).Where(k => k != null && double.IsFinite(k.Time) && float.IsFinite(k.Value)).OrderBy(k => k.Time)];

    public override float Eval(EffectContext c, double localTime)
    {
        if (Keys.Count == 0) return 0f;
        if (localTime < Keys[0].Time) return Keys[0].Value;
        for (int i = 1; i < Keys.Count; i++)
        {
            var (a, b) = (Keys[i - 1], Keys[i]);
            if (localTime < b.Time) // so b.Time > a.Time: a step (equal times) is never divided by
                return a.Value + (b.Value - a.Value) * (float)((localTime - a.Time) / (b.Time - a.Time));
        }
        return Keys[^1].Value;
    }
}

/// <summary>Min + (Max - Min) * music input.</summary>
public sealed record MusicParam(MusicInput Input, float Min, float Max) : ParamValue
{
    public override float Eval(EffectContext c, double localTime) => Min + (Max - Min) * c.Music.Get(Input);
}
