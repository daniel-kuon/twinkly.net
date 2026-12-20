namespace LightShow.Effects;

/// <summary>Everything an effect may read while rendering one frame.</summary>
public sealed class EffectContext
{
    /// <summary>Show time in seconds.</summary>
    public double Time { get; set; }
    /// <summary>Seconds since the previous frame.</summary>
    public double Dt { get; set; }
    public required LedGeometry Geometry { get; set; }
    public MusicFrame Music { get; set; } = MusicFrame.Silent;
    /// <summary>Base seed for effect randomness, so a show renders identically every time.</summary>
    public int Seed { get; set; }
}
