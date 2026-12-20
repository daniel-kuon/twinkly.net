namespace LightShow.Effects;

public enum MusicInput { Bass, Mid, Treble, Level, BeatPulse }

/// <summary>Music analysis at one instant. Continuous values are 0..1.</summary>
public sealed record MusicFrame(float Bass, float Mid, float Treble, float Level, float BeatPulse, bool Beat, bool Onset)
{
    public static readonly MusicFrame Silent = new(0f, 0f, 0f, 0f, 0f, false, false);

    public float Get(MusicInput i) => i switch
    {
        MusicInput.Bass => Bass,
        MusicInput.Mid => Mid,
        MusicInput.Treble => Treble,
        MusicInput.Level => Level,
        MusicInput.BeatPulse => BeatPulse,
        _ => throw new ArgumentOutOfRangeException(nameof(i)),
    };
}
