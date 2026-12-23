namespace LightShow.Effects;

/// <summary>Everything an effect may read while rendering one frame.</summary>
public sealed class EffectContext
{
    /// <summary>Show time in seconds.</summary>
    public double Time { get; set; }
    /// <summary>Seconds since the previous frame.</summary>
    public double Dt { get; set; }
    /// <summary>Seconds the clip being rendered lasts; 0 for what has no end (a scene).</summary>
    public double Length { get; set; }
    public required LedGeometry Geometry { get; set; }
    public MusicFrame Music { get; set; } = MusicFrame.Silent;
    /// <summary>Music analysis at any show time, for effects that add up a music-driven speed over the time already played.
    /// Without it, <see cref="Music"/> stands in for every past moment.</summary>
    public Func<double, MusicFrame>? MusicAt { get; init; }
    /// <summary>Base seed for effect randomness, so a show renders identically every time.</summary>
    public int Seed { get; set; }
    /// <summary>The renderer drawing this frame, through which <see cref="GroupInstanceEffect"/> finds its group in the show.
    /// Null when effects are rendered without a <see cref="ShowRenderer"/>.</summary>
    public ShowRenderer? Renderer { get; init; }
    /// <summary>The parameters of the designed effect whose layers are being rendered and their current values, which the
    /// formulas of those layers read by name. Null outside a designed effect.</summary>
    public DesignValues? Design { get; init; }
}
