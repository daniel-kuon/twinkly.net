namespace LightShow.Core;

/// <summary>Linear RGB color, nominally 0..1 per channel (may exceed the range until <see cref="Clamp01"/>).</summary>
public readonly record struct Rgb(float R, float G, float B)
{
    public static readonly Rgb Black = new(0f, 0f, 0f);
    public static readonly Rgb White = new(1f, 1f, 1f);

    /// <param name="h">Hue 0..1 (wraps).</param>
    /// <param name="s">Saturation 0..1.</param>
    /// <param name="v">Value 0..1.</param>
    public static Rgb FromHsv(float h, float s, float v)
    {
        float h6 = (h - MathF.Floor(h)) * 6f;
        static float Channel(float h6, float offset)
        {
            float k = (offset + h6) % 6f;
            return Math.Clamp(MathF.Min(k, 4f - k), 0f, 1f);
        }
        return new Rgb(
            v - v * s * Channel(h6, 5f),
            v - v * s * Channel(h6, 3f),
            v - v * s * Channel(h6, 1f));
    }

    public static Rgb operator +(Rgb a, Rgb b) => new(a.R + b.R, a.G + b.G, a.B + b.B);
    public static Rgb operator *(Rgb a, float k) => new(a.R * k, a.G * k, a.B * k);
    public static Rgb Lerp(Rgb a, Rgb b, float t) => a * (1f - t) + b * t;
    public Rgb Clamp01() => new(Math.Clamp(R, 0f, 1f), Math.Clamp(G, 0f, 1f), Math.Clamp(B, 0f, 1f));
}
