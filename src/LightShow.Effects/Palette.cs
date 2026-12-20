using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Evenly spaced color stops, linearly interpolated.</summary>
public sealed record Palette(string Name, Rgb[] Stops)
{
    /// <param name="t">0 = first stop, approaching 1 = last stop; wraps, so 1 is the first stop again.
    /// Repeat the first stop at the end for a seamless loop.</param>
    public Rgb Sample(float t)
    {
        if (Stops.Length == 0) return Rgb.Black;
        if (Stops.Length == 1) return Stops[0];
        float x = (t - MathF.Floor(t)) * (Stops.Length - 1);
        int i = Math.Min((int)x, Stops.Length - 2);
        return Rgb.Lerp(Stops[i], Stops[i + 1], x - i);
    }

    public static IReadOnlyList<Palette> BuiltIn { get; } =
    [
        new("Rainbow", [new(1, 0, 0), new(1, 1, 0), new(0, 1, 0), new(0, 1, 1), new(0, 0, 1), new(1, 0, 1), new(1, 0, 0)]),
        new("Fire", [new(0, 0, 0), new(0.6f, 0, 0), new(1, 0.35f, 0), new(1, 0.8f, 0.1f), new(1, 1, 0.7f)]),
        new("Ice", [new(0, 0.05f, 0.3f), new(0, 0.4f, 1), new(0.3f, 0.85f, 1), new(1, 1, 1)]),
        new("Christmas", [new(1, 0, 0), new(0, 0.7f, 0.1f), new(1, 1, 1), new(1, 0.7f, 0.1f), new(1, 0, 0)]),
        new("Warm", [new(1, 0.25f, 0), new(1, 0.55f, 0.1f), new(1, 0.8f, 0.4f), new(1, 0.55f, 0.1f), new(1, 0.25f, 0)]),
    ];
}
