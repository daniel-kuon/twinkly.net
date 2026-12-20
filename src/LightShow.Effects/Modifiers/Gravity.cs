using System.Numerics;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Lit LEDs below shed glowing particles in their own color. Subclasses decide how the particles move.
/// Params: threshold (brightness 0..1 above which an LED sheds particles), rate (particles per second per lit LED),
/// lifetime (seconds until a particle has faded out), size (meters around a particle that light up).</summary>
public abstract class ParticleModifier : Modifier
{
    // ponytail: hard cap, oldest particles dropped first. Raise it (and replace the brute-force search in Draw) if dense shows look thinned out.
    private const int MaxParticles = 2000;

    protected struct Particle
    {
        public Vector3 Position, Velocity;
        public Rgb Color;
        public float Age;
    }

    private readonly List<Particle> _particles = [];
    private Rgb[] _sum = [];      // scratch for Draw
    private float[] _weight = [];

    protected ParticleModifier() => Defaults(("threshold", 0.5f), ("rate", 6f), ("lifetime", 2f), ("size", 0.15f));

    protected override void Clear() => _particles.Clear();

    /// <summary>Move one particle forward by <paramref name="dt"/> seconds.</summary>
    protected abstract void Move(ref Particle p, EffectContext c, double time, float dt);

    protected override void Advance(EffectContext c, long step, ReadOnlySpan<Rgb> below)
    {
        double time = step * StepSeconds;
        const float dt = (float)StepSeconds;
        float threshold = P("threshold", c, time), chance = P("rate", c, time) * dt, lifetime = P("lifetime", c, time);

        var particles = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_particles);
        for (int p = 0; p < particles.Length; p++)
        {
            Move(ref particles[p], c, time, dt);
            particles[p].Age += dt;
        }
        int kept = 0;
        foreach (ref var p in particles)
            if (p.Age < lifetime) particles[kept++] = p;
        _particles.RemoveRange(kept, _particles.Count - kept);

        for (int i = 0; i < below.Length; i++)
        {
            var color = below[i];
            if (0.2126f * color.R + 0.7152f * color.G + 0.0722f * color.B > threshold && Fx.Hash(c.Seed, (int)step, i) < chance)
                _particles.Add(new Particle { Position = c.Geometry.Position[i], Color = color });
        }
        if (_particles.Count > MaxParticles) _particles.RemoveRange(0, _particles.Count - MaxParticles);
    }

    protected override void Draw(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        float lifetime = MathF.Max(P("lifetime", c, localTime), 1e-3f), size = MathF.Max(P("size", c, localTime), 1e-3f);
        if (_sum.Length != output.Length) (_sum, _weight) = (new Rgb[output.Length], new float[output.Length]);
        var (sum, weight) = (_sum, _weight);
        Array.Clear(sum);
        Array.Clear(weight);

        foreach (var p in _particles)
        {
            // ponytail: brute-force nearest LED per particle, O(particles × LEDs) per frame. Fine at 400 LEDs; use a spatial grid for thousands.
            int nearest = 0;
            float best = float.MaxValue;
            for (int i = 0; i < g.Count; i++)
            {
                float d = Vector3.DistanceSquared(g.Position[i], p.Position);
                if (d < best) (best, nearest) = (d, i);
            }

            // The particle lights its nearest LED and that LED's 5 nearest neighbors, weaker with distance.
            float fade = 1f - p.Age / lifetime;
            var neighbors = g.Neighbors[nearest];
            for (int n = -1; n < Math.Min(5, neighbors.Length); n++)
            {
                int i = n < 0 ? nearest : neighbors[n];
                float w = fade * (1f - Vector3.Distance(g.Position[i], p.Position) / size);
                if (!(w > 0f)) continue;
                sum[i] += p.Color * w;
                weight[i] += w;
            }
        }

        for (int i = 0; i < output.Length; i++)
            if (weight[i] > 0f)
                output[i] = Fx.Px((sum[i] * (1f / weight[i])).Clamp01(), weight[i]);
    }
}

/// <summary>Lit LEDs drip particles that fall and bounce off the floor (the lowest LED).
/// Params: gravity (m/s²), bounce (share of the speed kept after hitting the floor, 0..1), plus those of <see cref="ParticleModifier"/>.</summary>
public sealed class Gravity : ParticleModifier
{
    private LedGeometry? _geometry;
    private float _floor;

    public Gravity() => Defaults(("gravity", 1.5f), ("bounce", 0.5f));

    protected override void Move(ref Particle p, EffectContext c, double time, float dt)
    {
        if (!ReferenceEquals(_geometry, c.Geometry))
        {
            _geometry = c.Geometry;
            _floor = c.Geometry.Count > 0 ? c.Geometry.Position.Min(v => v.Y) : 0f;
        }

        p.Velocity.Y -= P("gravity", c, time) * dt;
        p.Position += p.Velocity * dt;
        if (p.Position.Y < _floor)
        {
            p.Position.Y = 2f * _floor - p.Position.Y;
            p.Velocity.Y = -p.Velocity.Y * Fx.Sat(P("bounce", c, time));
        }
    }
}
