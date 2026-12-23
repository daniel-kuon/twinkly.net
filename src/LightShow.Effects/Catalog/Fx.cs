using System.Numerics;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>An effect whose parameters all have defaults set in its constructor.</summary>
public abstract class CatalogEffect : Effect
{
    protected void Defaults(params ReadOnlySpan<(string Name, float Value)> defaults)
    {
        foreach (var (name, value) in defaults) Params[name] = new ConstantParam(value);
    }

    protected float P(string name, EffectContext c, double localTime) => P(name, c, localTime, 0f);

    /// <summary>The parameters x, y, z now, as one point.</summary>
    protected Vector3 CenterNow(EffectContext c, double localTime) => new(P("x", c, localTime), P("y", c, localTime), P("z", c, localTime));

    private const double Step = 1.0 / 60.0;
    private const int WindowSteps = 600; // 10 s
    private readonly Dictionary<string, (int Steps, double Sum)> _phases = [];

    /// <summary>Distance travelled so far at the speed given by parameter <paramref name="name"/>: its integral from 0 to
    /// <paramref name="localTime"/>. A changing speed therefore speeds the motion up or slows it down instead of making it jump.
    /// A constant speed gives exactly speed × time. Anything else is summed on a fixed 1/60 s grid starting at 0, and progress
    /// is remembered between calls. Up to 10 s the result depends only on <paramref name="localTime"/>, not on which frames were
    /// rendered before. Starting later than that with nothing remembered (after a reset, a seek back, or in a fresh copy),
    /// only the last 10 s are summed and the time before counts at their average speed: exact for a formula that gives a
    /// constant, approximate for a speed that moves. So the cost never grows with the time played.</summary>
    protected float Phase(string name, EffectContext c, double localTime)
    {
        if (!Params.TryGetValue(name, out var speed)) return 0f;
        if (speed is ConstantParam constant) return (float)(constant.Value * localTime);
        if (!(localTime > 0)) return 0f;

        double start = c.Time - localTime; // show time at which this effect began
        var past = new EffectContext { Geometry = c.Geometry, Seed = c.Seed, Dt = c.Dt, MusicAt = c.MusicAt, Design = c.Design, Length = c.Length };
        double SpeedAt(double tau)
        {
            past.Time = start + tau;
            past.Music = c.MusicAt?.Invoke(past.Time) ?? c.Music;
            return speed.Eval(past, tau);
        }

        int target = (int)Math.Min(localTime / Step, int.MaxValue);
        var (steps, sum) = _phases.GetValueOrDefault(name);
        if (steps > target) (steps, sum) = (0, 0.0); // went back in time
        if (steps == 0 && target > WindowSteps)
        {
            double window = 0;
            for (int s = target - WindowSteps; s < target; s++) window += SpeedAt((s + 0.5) * Step) * Step;
            (steps, sum) = (target, window * target / WindowSteps);
        }
        for (; steps < target; steps++) sum += SpeedAt((steps + 0.5) * Step) * Step;
        _phases[name] = (steps, sum);
        double rest = localTime - target * Step;
        return (float)(sum + SpeedAt(target * Step + rest / 2) * rest);
    }

    public override void Reset() => _phases.Clear();
}

/// <summary>An effect colored from a palette of the show (<see cref="Show.Palettes"/>) or one of the <see cref="Palette.BuiltIn"/> ones.</summary>
public abstract class PaletteEffect : CatalogEffect
{
    /// <summary>Before the name of a palette parameter of the designed effect this effect is part of: <c>param:glow</c>.</summary>
    public const string ParamPrefix = "param:";

    /// <summary>Name of the palette, or <see cref="ParamPrefix"/> and the name of a palette parameter, which stands for the
    /// palette the use chose. The show's own palettes are looked at first (only when rendered by a
    /// <see cref="ShowRenderer"/>), then the built-in ones; an unknown name falls back to the first built-in one.</summary>
    public string PaletteName { get; set; } = "Rainbow";

    protected Palette PalFor(EffectContext c)
    {
        string name = PaletteName ?? ""; // a file may say null; then it is the fallback below
        if (c.Design != null && name.StartsWith(ParamPrefix, StringComparison.Ordinal) &&
            c.Design.Palettes.TryGetValue(name[ParamPrefix.Length..], out string? chosen))
            name = chosen;
        return c.Renderer?.Show.Palettes.Find(p => p.Name == name)
               ?? Palette.BuiltIn.FirstOrDefault(p => p.Name == name) ?? Palette.BuiltIn[0];
    }
}

/// <summary>An effect drawn in a single color.</summary>
public abstract class ColorEffect : CatalogEffect
{
    public Rgb Color { get; set; } = Rgb.White;
}

/// <summary>Shared math for the catalog. All randomness is a pure function of its inputs, so any frame can be rendered on its own.</summary>
internal static class Fx
{
    public const float Tau = MathF.PI * 2f;

    public static float Sat(float v) => Math.Clamp(v, 0f, 1f);
    public static float Frac(float v) => v - MathF.Floor(v);
    /// <summary>Clamps to 0..1 and eases both ends.</summary>
    public static float Smooth(float v)
    {
        v = Sat(v);
        return v * v * (3f - 2f * v);
    }

    public static Rgba Px(Rgb c, float alpha) => new(c.R, c.G, c.B, Sat(alpha));

    /// <summary>Palette as a ramp from first stop (0) to last stop (1), without wrapping.</summary>
    public static Rgb Ramp(Palette p, float v) => p.Sample(Sat(v) * 0.999f);

    /// <summary>Uniform 0..1 (exclusive) from integers.</summary>
    public static float Hash(int seed, int a, int b = 0, int c = 0)
    {
        static uint Mix(uint h)
        {
            h ^= h >> 16; h *= 0x7FEB352Du; h ^= h >> 15; h *= 0x846CA68Bu; h ^= h >> 16;
            return h;
        }
        return (Mix(Mix(Mix(Mix((uint)seed + 0x9E3779B9u) ^ (uint)a) ^ (uint)b) ^ (uint)c) >> 8) * (1f / 16777216f);
    }

    /// <summary>Smooth 3D value noise, 0..1, one feature per unit.</summary>
    public static float Noise(float x, float y, float z, int seed)
    {
        float fx = MathF.Floor(x), fy = MathF.Floor(y), fz = MathF.Floor(z);
        int xi = (int)fx, yi = (int)fy, zi = (int)fz;
        float u = Smooth(x - fx), v = Smooth(y - fy), w = Smooth(z - fz);
        float Row(int dy, int dz) => float.Lerp(Hash(seed, xi, yi + dy, zi + dz), Hash(seed, xi + 1, yi + dy, zi + dz), u);
        return float.Lerp(float.Lerp(Row(0, 0), Row(1, 0), v), float.Lerp(Row(0, 1), Row(1, 1), v), w);
    }

    /// <summary>Two octaves of <see cref="Noise"/>, 0..1.</summary>
    public static float Fbm(float x, float y, float z, int seed) =>
        Noise(x, y, z, seed) * 0.65f + Noise(x * 2f, y * 2f, z * 2f, seed + 1) * 0.35f;

    /// <summary>Brightness 0..1 of LED <paramref name="i"/> when LEDs light up briefly at random moments: quick attack, soft decay.</summary>
    /// <param name="density">Chance that the LED lights up at all within one window of 2 × <paramref name="life"/>.</param>
    /// <param name="life">Seconds one flash lasts.</param>
    /// <param name="flash">Identifies the flash, to derive e.g. its color.</param>
    public static float Pop(int seed, int i, float t, float density, float life, out int flash)
    {
        // Time is cut into windows of two lifetimes, shifted per LED; a flash starts in the first half so it ends inside its window.
        float window = t / (2f * MathF.Max(life, 1e-3f)) + Hash(seed, i, -1);
        flash = (int)MathF.Floor(window);
        if (Hash(seed, i, flash) >= density) return 0f;
        float p = Frac(window) * 2f - Hash(seed, i, flash, 1);
        return p is > 0f and < 1f ? MathF.Min(p * 6f, 1f) * (1f - p) * (1f - p) : 0f;
    }

    /// <summary>Brightness 0..1 of soft blobs drifting down through LED <paramref name="i"/>.</summary>
    /// <param name="fallen">Heights fallen so far.</param>
    /// <param name="stretch">Below 1 stretches the blobs vertically into streaks.</param>
    public static float Fall(EffectContext c, int i, float fallen, float density, float scale, float stretch)
    {
        var n = c.Geometry.Normalized[i];
        float noise = Noise(n.X * scale, (n.Y + fallen) * scale * stretch, n.Z * scale, c.Seed);
        return Smooth((noise - (0.85f - 0.5f * density)) / 0.15f);
    }

    /// <summary>Soft shell of radius <paramref name="radius"/> around <paramref name="center"/> (normalized coordinates): 1 on the shell, 0 beyond <paramref name="width"/>.</summary>
    public static float Shell(Vector3 p, Vector3 center, float radius, float width) =>
        Smooth(1f - MathF.Abs(Vector3.Distance(p, center) - radius) / MathF.Max(width, 1e-3f));
}
