using System.Numerics;
using System.Text.Json.Serialization;
using LightShow.Core;
using static LightShow.Effects.Fx;

namespace LightShow.Effects;

/// <summary>Any number of balls placed in the installation, each in its own color: the LEDs inside a ball light up.
/// Ball k (counted from 1) has the color <see cref="Colors"/>[k - 1] and the params "k.x", "k.y", "k.z" (center), "k.radius",
/// "k.inner" (radius of a hole in the middle, 0 = solid), "k.softness" (0..1, the share of the radius over which the edge
/// fades out, and of the hole's radius over which the hole fades in; 0 = hard edges) and "k.brightness". All can be keyframed,
/// follow the music or a formula, so each ball can move, grow and pulse.
/// <para>Centers and radii are in <see cref="Unit"/> and distances are measured in meters, exactly as for <see cref="SphereEffect"/>.
/// Where balls overlap, the brightest wins per color channel.</para></summary>
public sealed class Balls : CatalogEffect, IJsonOnDeserialized
{
    // Parameter names per ball ("1.x", ...), built once: rendering must not make strings every frame.
    private static string[][] _keys = [];

    private static string[] KeysOf(int k)
    {
        var keys = _keys;
        if (k > keys.Length) // swapped in as one reference, so other threads see the old or the new table, both complete
            _keys = keys = [.. Enumerable.Range(1, Math.Max(k, keys.Length * 2)).Select(n => ParamNames.Select(name => $"{n}.{name}").ToArray())];
        return keys[k - 1];
    }

    /// <summary>The parameters every ball has; ball k stores them as "k.name".</summary>
    public static IReadOnlyList<string> ParamNames { get; } = ["x", "y", "z", "radius", "inner", "softness", "brightness"];

    /// <summary>The most balls one effect holds: every ball is worked out for every LED in every frame.</summary>
    public const int MaxBalls = 64;

    public Balls() => AddBall(Rgb.White);

    public CoordinateUnit Unit { get; set; } = CoordinateUnit.Percent;

    /// <summary>One color per ball; there are as many balls as colors.</summary>
    public List<Rgb> Colors { get; set => field = value ?? []; } = [];

    /// <summary>A loaded file decides how many balls there are: parameters of balls beyond <see cref="Colors"/> are dropped,
    /// among them those of the ball every new instance starts with. Balls beyond <see cref="MaxBalls"/> are dropped too:
    /// shows come in packages from elsewhere.</summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        if (Colors.Count > MaxBalls) Colors.RemoveRange(MaxBalls, Colors.Count - MaxBalls);
        foreach (string key in Params.Keys.ToArray())
            if (key.IndexOf('.') is > 0 and var dot && int.TryParse(key.AsSpan(0, dot), out int k) && k > Colors.Count
                && ParamNames.Contains(key[(dot + 1)..]))
                Params.Remove(key);
    }

    /// <summary>Adds a ball with default parameters, a little beside the previous one so it can be seen.</summary>
    /// <returns>The number of the new ball (counted from 1), or -1 if there are <see cref="MaxBalls"/> already: then nothing is added.</returns>
    public int AddBall(Rgb color)
    {
        if (Colors.Count >= MaxBalls) return -1;
        Colors.Add(color);
        int k = Colors.Count;
        Defaults(($"{k}.x", 0.3f + 0.2f * (k % 3)), ($"{k}.y", 0.5f), ($"{k}.z", 0.5f), ($"{k}.radius", 0.2f),
            ($"{k}.inner", 0f), ($"{k}.softness", 0.2f), ($"{k}.brightness", 1f));
        return k;
    }

    /// <summary>Removes ball <paramref name="k"/> (counted from 1) with its color and parameters; the balls after it move down
    /// one number. Does nothing if there is no such ball.</summary>
    public void RemoveBall(int k)
    {
        if (k < 1 || k > Colors.Count) return;
        foreach (string name in ParamNames)
        {
            Params.Remove($"{k}.{name}");
            for (int j = k + 1; j <= Colors.Count; j++)
                if (Params.Remove($"{j}.{name}", out var value)) Params[$"{j - 1}.{name}"] = value;
        }
        Colors.RemoveAt(k - 1);
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        var g = c.Geometry;
        // While adding up, output holds color × alpha per channel and the highest alpha so far.
        for (int k = 1; k <= Colors.Count; k++)
        {
            var key = KeysOf(k); // in the order of ParamNames
            var color = Colors[k - 1];
            var center = Units.ToMeters(new Vector3(P(key[0], c, localTime), P(key[1], c, localTime), P(key[2], c, localTime)), Unit, g);
            float radius = Units.LengthToMeters(P(key[3], c, localTime), Unit, g), inner = Units.LengthToMeters(P(key[4], c, localTime), Unit, g);
            float softness = Sat(P(key[5], c, localTime)), brightness = Sat(P(key[6], c, localTime));
            if (!(radius > 0f) || !(brightness > 0f)) continue; // also NaN, and a ball without parameters
            for (int i = 0; i < g.Count; i++)
            {
                float d = Vector3.Distance(g.Position[i], center);
                float alpha = Inside(d, radius, softness);
                if (inner > 0f) alpha = MathF.Min(alpha, 1f - Inside(d, inner, softness));
                alpha *= brightness;
                if (!(alpha > 0f)) continue; // also NaN, from a center that is not a number
                var o = output[i];
                output[i] = new Rgba(MathF.Max(o.R, color.R * alpha), MathF.Max(o.G, color.G * alpha), MathF.Max(o.B, color.B * alpha), MathF.Max(o.A, alpha));
            }
        }
        // Layers are blended as color × alpha, so the color goes out undimmed: one ball alone is its color at its alpha, like a Sphere.
        for (int i = 0; i < g.Count; i++)
            if (output[i] is { A: > 0f } o) output[i] = new Rgba(o.R / o.A, o.G / o.A, o.B / o.A, o.A);

        // 1 inside a sphere of this radius, fading to 0 over the outer share "softness" of it: the solid Sphere effect.
        static float Inside(float d, float radius, float softness) =>
            softness > 0f ? Smooth((radius - d) / (softness * radius)) : d <= radius ? 1f : 0f;
    }
}
