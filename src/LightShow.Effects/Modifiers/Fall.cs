using System.Numerics;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Everything lit below falls down as one piece and bounces off the floor (the lowest LED) until it lies there:
/// a ball drops. It starts to fall when this begins, and again whenever all was dark in between.
/// Params: gravity (m/s²), bounce (share of the speed kept after hitting the floor, 0..1), threshold (brightness 0..1; LEDs
/// no brighter than this stay where they are, so a dim background does not fall along).</summary>
public sealed class Fall : Modifier
{
    private float _fallen, _speed; // meters below where it started, meters per second downwards

    public Fall() => Defaults(("gravity", 1.5f), ("bounce", 0.5f), ("threshold", 0f));

    protected override void Clear() => (_fallen, _speed) = (0f, 0f);

    private static bool Lit(Rgb c, float threshold) => MathF.Max(c.R, MathF.Max(c.G, c.B)) > threshold;

    protected override void Advance(EffectContext c, long step, ReadOnlySpan<Rgb> below)
    {
        double time = step * StepSeconds;
        const float dt = (float)StepSeconds;
        float threshold = P("threshold", c, time), lowest = float.PositiveInfinity;
        for (int i = 0; i < below.Length; i++)
            if (Lit(below[i], threshold)) lowest = MathF.Min(lowest, c.Geometry.Position[i].Y);
        if (!float.IsFinite(lowest))
        {
            Clear(); // nothing there: what lights up next falls from where it is
            return;
        }

        float gravity = MathF.Max(P("gravity", c, time), 0f), room = MathF.Max(lowest - c.Geometry.Min.Y, 0f);
        _speed += gravity * dt;
        _fallen += _speed * dt;
        if (_fallen < room) return;
        _speed *= Fx.Sat(P("bounce", c, time));
        if (_speed <= 2f * gravity * dt) (_fallen, _speed) = (room, 0f); // too slow to leave the floor again: it lies there
        else (_fallen, _speed) = (MathF.Max(2f * room - _fallen, 0f), -_speed);
    }

    protected override void Draw(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        if (!(_fallen > 0f)) return;
        var g = c.Geometry;
        float threshold = P("threshold", c, localTime);
        for (int i = 0; i < output.Length; i++)
        {
            // An LED shows what was that far above it, mixed from the LEDs around that place. Above the topmost LED is nothing.
            var from = g.Position[i] + new Vector3(0f, _fallen, 0f);
            Rgb falling = default;
            float lit = 0f, all = 0f;
            if (from.Y <= g.Max.Y + 0.001f) // a millimeter for rounding
            {
                int nearest = g.Nearest(from);
                var around = g.Neighbors[nearest];
                for (int n = -1; n < around.Length; n++)
                {
                    int k = n < 0 ? nearest : around[n];
                    float weight = 1f / (Vector3.DistanceSquared(g.Position[k], from) + 1e-8f);
                    all += weight;
                    if (!Lit(below[k], threshold)) continue;
                    lit += weight;
                    falling += below[k] * weight;
                }
            }
            bool left = Lit(below[i], threshold); // what was lit here is gone from here
            if (!left && lit == 0f) continue;
            var stays = left ? Rgb.Black : below[i];
            output[i] = Fx.Px(all > 0f ? falling * (1f / all) + stays * (1f - lit / all) : stays, 1f);
        }
    }
}
