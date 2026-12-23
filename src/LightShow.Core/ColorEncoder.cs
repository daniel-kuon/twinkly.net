namespace LightShow.Core;

/// <summary>Converts linear <see cref="Rgb"/> frames to device bytes. All per-LED byte orders live here.</summary>
public static class ColorEncoder
{
    // Byte orders: RGB = R,G,B; RGBW = W,R,G,B.

    /// <summary>AWW byte order on the wire. Unverified on hardware — confirm or correct here only.</summary>
    public static ReadOnlySpan<AwwChannel> AwwOrder => [AwwChannel.Amber, AwwChannel.Warm, AwwChannel.Cold];

    /// <summary>How much warm white stands in for green that an AWW LED cannot show (0 = green is dark, 1 = as bright as white).
    /// Unverified on hardware — tune here only.</summary>
    public const float AwwGreenToWarm = 0.5f;

    public static int BytesPerLed(ColorFormat f) => f switch
    {
        ColorFormat.Rgb or ColorFormat.Aww => 3,
        ColorFormat.Rgbw => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(f)),
    };

    public static void Encode(ReadOnlySpan<Rgb> src, ColorFormat f, Span<byte> dst)
    {
        int n = BytesPerLed(f);
        if (dst.Length < src.Length * n)
            throw new ArgumentException($"Destination needs {src.Length * n} bytes, got {dst.Length}.", nameof(dst));

        for (int i = 0; i < src.Length; i++)
        {
            var c = new Rgb(NanToZero(src[i].R), NanToZero(src[i].G), NanToZero(src[i].B)).Clamp01();
            var o = dst.Slice(i * n, n);
            float white = MathF.Min(c.R, MathF.Min(c.G, c.B));
            switch (f)
            {
                case ColorFormat.Rgb:
                    o[0] = ToByte(c.R); o[1] = ToByte(c.G); o[2] = ToByte(c.B);
                    break;
                case ColorFormat.Rgbw:
                    o[0] = ToByte(white); o[1] = ToByte(c.R - white); o[2] = ToByte(c.G - white); o[3] = ToByte(c.B - white);
                    break;
                case ColorFormat.Aww:
                    // ponytail: naive mapping, tune against real AWW hardware. The neutral (min) part is split
                    // warm/cold by blue-vs-red balance (equal for pure white), leftover red -> amber,
                    // leftover blue -> cold. AWW LEDs cannot show green: leftover green becomes some warm white
                    // (AwwGreenToWarm), so the green parts of a palette are dimmer rather than dark.
                    float maxRb = MathF.Max(c.R, c.B);
                    float coldShare = maxRb > 0f ? 0.5f + 0.5f * (c.B - c.R) / maxRb : 0.5f;
                    float amber = c.R - white;
                    float warm = MathF.Min(1f, white * (1f - coldShare) + (c.G - white) * AwwGreenToWarm);
                    float cold = MathF.Min(1f, white * coldShare + (c.B - white));
                    var order = AwwOrder;
                    for (int k = 0; k < 3; k++)
                        o[k] = ToByte(order[k] switch { AwwChannel.Amber => amber, AwwChannel.Warm => warm, _ => cold });
                    break;
            }
        }
    }

    private static float NanToZero(float v) => float.IsNaN(v) ? 0f : v;

    private static byte ToByte(float v) => (byte)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f, MidpointRounding.AwayFromZero);
}
