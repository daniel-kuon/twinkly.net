using LightShow.Core;

namespace LightShow.Effects;

/// <summary>An effect that changes what is below it and remembers earlier frames (trails, particles).
/// Its memory moves forward in fixed steps of <see cref="StepSeconds"/>, so the result does not depend on the output frame rate.
/// <see cref="ShowRenderer"/> renders every step in turn, so each step sees what was below at exactly that moment.
/// Rendered any other way, the modifier catches up by itself and uses the current frame below for the steps in between.</summary>
public abstract class Modifier : CatalogEffect
{
    public const double StepSeconds = 1.0 / 60;

    /// <summary>Longest gap, in steps (0.5 s), that is caught up after a pause or jump; anything older is dropped.</summary>
    internal const int MaxCatchUpSteps = 30;

    private long _steps;

    /// <summary>How far back this modifier remembers, in seconds: what was below it longer ago than this no longer shows in
    /// its output. <see cref="ShowRenderer"/> replays no more than this after a seek. Infinity when it never forgets.
    /// A method, not a property, so it is never written into a saved show (infinity is not valid JSON).</summary>
    public virtual double GetMemorySeconds() => double.PositiveInfinity;

    /// <summary>Largest value parameter <paramref name="name"/> can take, for <see cref="GetMemorySeconds"/>; NaN if it is not set.</summary>
    protected double MaxParam(string name) => Params.GetValueOrDefault(name) switch
    {
        ConstantParam c => c.Value,
        KeyframeParam { Keys.Count: > 0 } k => k.Keys.Max(key => key.Value),
        MusicParam m => Math.Max(m.Min, m.Max),
        _ => double.NaN,
    };

    /// <summary>Number of the step that ends at or just before <paramref name="time"/>.</summary>
    internal static long StepAt(double time) => (long)Math.Floor(time / StepSeconds + 1e-6);

    public sealed override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        long target = StepAt(localTime);
        if (target < _steps) Reset(); // went back in time
        if (target - _steps > MaxCatchUpSteps) _steps = target - MaxCatchUpSteps;
        for (; _steps < target; _steps++) Advance(c, _steps, below);
        Draw(c, localTime, below, output);
    }

    public override void Reset()
    {
        base.Reset();
        _steps = 0;
        Clear();
    }

    /// <summary>Forget everything remembered from earlier frames.</summary>
    protected abstract void Clear();

    /// <summary>Move the remembered state forward by one <see cref="StepSeconds"/>.</summary>
    /// <param name="step">Steps since the effect started. Randomness must come from <c>Fx.Hash(c.Seed, step, led)</c> only.</param>
    protected abstract void Advance(EffectContext c, long step, ReadOnlySpan<Rgb> below);

    /// <summary>Write the frame from the remembered state, without changing it.</summary>
    protected abstract void Draw(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output);
}
