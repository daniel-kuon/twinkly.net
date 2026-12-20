using System.Numerics;

namespace LightShow.Scanning.Simulation;

/// <summary>
/// Ground-truth LED layout for tests and demo mode. World frame: meters, right-handed, +Y up, tree base
/// center at the origin. <see cref="OutwardNormals"/> are unit vectors pointing away from the tree surface
/// at each LED; they drive the occlusion rule in <see cref="SyntheticObservations"/>.
/// </summary>
public sealed record SyntheticTree(Vector3[] Positions, Vector3[] OutwardNormals)
{
    /// <summary>
    /// LEDs on a spiral wound <paramref name="turns"/> times around a cone (base at y = 0, tip at
    /// y = <paramref name="height"/>), evenly spaced along the string, each jittered by ±3 cm per axis
    /// (y clamped to [0, height]). Index 0 is at the base. Normals are the unjittered cone surface normals.
    /// </summary>
    public static SyntheticTree Cone(int leds = 400, float height = 2f, float baseRadius = 0.6f, int turns = 12, int seed = 1)
    {
        var rng = new Random(seed);
        var positions = new Vector3[leds];
        var normals = new Vector3[leds];
        for (var i = 0; i < leds; i++)
        {
            // Arc length per unit height is proportional to the radius, so equal string spacing means
            // equal steps in 1 - (1 - t)².
            var t = 1 - Math.Sqrt(1 - (i + 0.5) / leds);
            var angle = 2 * Math.PI * turns * t;
            var (sin, cos) = Math.SinCos(angle);
            var radius = baseRadius * (1 - t);
            float Jitter() => (float)(rng.NextDouble() * 0.06 - 0.03);

            positions[i] = new Vector3(
                (float)(radius * cos) + Jitter(),
                Math.Clamp((float)(t * height) + Jitter(), 0f, height),
                (float)(radius * sin) + Jitter());
            normals[i] = Vector3.Normalize(new Vector3((float)cos * height, baseRadius, (float)sin * height));
        }
        return new SyntheticTree(positions, normals);
    }
}
