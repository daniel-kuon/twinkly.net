using System.Numerics;

namespace LightShow.Effects;

/// <summary>Lit LEDs shed particles that float away at a steady speed and circle the vertical axis through the origin.
/// Params: vx, vy, vz (m/s), spin (radians/s, toward growing <see cref="LedGeometry.Angle"/>),
/// plus those of <see cref="ParticleModifier"/>.</summary>
public sealed class Drift : ParticleModifier
{
    public Drift() => Defaults(("vx", 0f), ("vy", 0.3f), ("vz", 0f), ("spin", 0f));

    protected override void Move(ref Particle p, EffectContext c, double time, float dt)
    {
        var (sin, cos) = MathF.SinCos(P("spin", c, time) * dt);
        var at = p.Position;
        p.Position = new Vector3(at.X * cos - at.Z * sin, at.Y, at.X * sin + at.Z * cos)
                     + new Vector3(P("vx", c, time), P("vy", c, time), P("vz", c, time)) * dt;
    }
}
