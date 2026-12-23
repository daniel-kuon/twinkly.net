using System.Numerics;
using LightShow.Core;
using static LightShow.Effects.Fx;

namespace LightShow.Effects;

/// <summary>Short glints on random LEDs.
/// Params: density (share of LEDs glinting per 2 × duration), duration (seconds per glint).</summary>
public sealed class Sparkle : ColorEffect
{
    public Sparkle() => Defaults(("density", 0.1f), ("duration", 0.3f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        float density = P("density", c, localTime), duration = P("duration", c, localTime);
        for (int i = 0; i < output.Length; i++)
            output[i] = Px(Color, Pop(c.Seed, i, (float)localTime, density, duration, out _));
    }
}

/// <summary>Random LEDs popping up in random palette colors and fading out slowly.
/// Params: density (share of LEDs lighting per 2 × duration), duration (seconds per pop).</summary>
public sealed class Confetti : PaletteEffect
{
    public Confetti() => Defaults(("density", 0.35f), ("duration", 1.2f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var pal = PalFor(c);
        float density = P("density", c, localTime), duration = P("duration", c, localTime);
        for (int i = 0; i < output.Length; i++)
        {
            float v = Pop(c.Seed, i, (float)localTime, density, duration, out int flash);
            output[i] = Px(pal.Sample(Hash(c.Seed, i, flash, 2)), v);
        }
    }
}

/// <summary>LEDs come on one by one in random order until all are lit, hold, then go out in reverse; each round has a new order and colors.
/// Params: period (seconds per round).</summary>
public sealed class RandomFill : PaletteEffect
{
    public RandomFill()
    {
        PaletteName = "Christmas";
        Defaults(("period", 10f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        const float Fade = 0.05f; // share of the fill during which one LED fades in
        var pal = PalFor(c);
        float rounds = (float)localTime / MathF.Max(P("period", c, localTime), 1e-3f), p = Frac(rounds);
        int round = (int)MathF.Floor(rounds);
        float level = Sat(MathF.Min(p, 1f - p) / 0.4f) * (1f + Fade); // 40 % filling, 20 % full, 40 % emptying
        for (int i = 0; i < output.Length; i++)
            output[i] = Px(pal.Sample(Hash(c.Seed, i, round, 1)), (level - Hash(c.Seed, i, round)) / Fade);
    }
}

/// <summary>Bright heads with fading tails streaking from the top down, each at a random side.
/// Params: count (meteors at once, up to 32), speed (falls/s), tail (length, share of the height), width (normalized arc width).</summary>
public sealed class Meteors : PaletteEffect
{
    private const int Max = 32;
    private const float Front = 0.06f; // height over which the head fades in, so it glides at low frame rates

    public Meteors()
    {
        PaletteName = "Ice";
        Defaults(("count", 4f), ("speed", 0.45f), ("tail", 0.45f), ("width", 0.25f));
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        var pal = PalFor(c);
        int count = (int)Math.Clamp(MathF.Round(P("count", c, localTime)), 0f, Max);
        float tail = MathF.Max(P("tail", c, localTime), 1e-3f), width = MathF.Max(P("width", c, localTime), 1e-3f);
        float fallen = Phase("speed", c, localTime);
        Span<float> angle = stackalloc float[Max], head = stackalloc float[Max];
        for (int m = 0; m < count; m++)
        {
            float falls = fallen + Hash(c.Seed, m, -1);
            angle[m] = Hash(c.Seed, m, (int)MathF.Floor(falls)) * Tau;
            head[m] = 1.05f - Frac(falls) * (1.1f + tail); // from just above the top until the tail has left the bottom
        }
        for (int i = 0; i < g.Count; i++)
        {
            float best = 0f;
            for (int m = 0; m < count; m++)
            {
                float behind = g.Height[i] - head[m];
                if (behind < -Front || behind > tail) continue;
                float turn = (g.Angle[i] - angle[m]) / Tau;
                float arc = MathF.Abs(turn - MathF.Round(turn)) * Tau * g.Radius[i];
                float along = behind < 0f ? 1f + behind / Front : 1f - behind / tail;
                best = MathF.Max(best, along * along * Smooth(1f - arc / width));
            }
            output[i] = Px(Ramp(pal, best), best);
        }
    }
}

/// <summary>Bursts at random spots: a flash that expands into a glittering, fading shell, each burst in its own palette color.
/// Params: count (bursts at once, up to 16), rate (bursts/s per slot), size (final radius, normalized).</summary>
public sealed class Fireworks : PaletteEffect
{
    private const int Max = 16;

    public Fireworks() => Defaults(("count", 3f), ("rate", 0.6f), ("size", 0.5f));

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        if (g.Count == 0) return;
        var pal = PalFor(c);
        int count = (int)Math.Clamp(MathF.Round(P("count", c, localTime)), 0f, Max);
        float size = P("size", c, localTime), fired = Phase("rate", c, localTime);
        Span<Vector3> center = stackalloc Vector3[Max];
        Span<Rgb> color = stackalloc Rgb[Max];
        Span<float> age = stackalloc float[Max];
        Span<int> burst = stackalloc int[Max];
        for (int s = 0; s < count; s++)
        {
            float bursts = fired + Hash(c.Seed, s, -1);
            burst[s] = (int)MathF.Floor(bursts);
            age[s] = Frac(bursts);
            // Centered on a random LED, so every burst is where there are lights to show it.
            center[s] = g.Normalized[Math.Min((int)(Hash(c.Seed, s, burst[s]) * g.Count), g.Count - 1)];
            color[s] = pal.Sample(Hash(c.Seed, s, burst[s], 1));
        }
        for (int i = 0; i < g.Count; i++)
        {
            float best = 0f;
            var bestColor = Rgb.Black;
            for (int s = 0; s < count; s++)
            {
                float p = age[s], fade = (1f - p) * (1f - p);
                float v = Shell(g.Normalized[i], center[s], size * (1f - fade), size * 0.35f) * fade
                    * (0.35f + 0.65f * Hash(c.Seed, i, burst[s], s + 2));
                if (v > best) (best, bestColor) = (v, color[s]);
            }
            output[i] = Px(bestColor, best);
        }
    }
}
