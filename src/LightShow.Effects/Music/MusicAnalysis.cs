using System.Text.Json;

namespace LightShow.Effects;

/// <summary>What <see cref="MusicAnalyzer"/> found in a song. Plug <see cref="At"/> into <c>MusicAt</c>.</summary>
public sealed class MusicAnalysis
{
    public int Version { get; set; } = 1;

    /// <summary>Analysis frames per second. Frame <c>i</c> describes the time <c>i / FrameRate</c>.</summary>
    public double FrameRate { get; set; } = 100;

    /// <summary>Per analysis frame, 0..1 (normalized by the 98th percentile).</summary>
    public float[] Bass { get; set; } = [];
    public float[] Mid { get; set; } = [];
    public float[] Treble { get; set; } = [];
    public float[] Level { get; set; } = [];

    /// <summary>Beat times in seconds, ascending.</summary>
    public double[] Beats { get; set; } = [];

    /// <summary>Onset times in seconds, ascending.</summary>
    public double[] Onsets { get; set; } = [];

    /// <summary>Beats per minute, 0 when the song has no clear tempo.</summary>
    public double Tempo { get; set; }

    /// <summary>Length of the song in seconds.</summary>
    public double Duration { get; set; }

    /// <summary>Peak absolute sample value, 200 per second, for drawing the waveform.</summary>
    public float[] WaveformPeaks { get; set; } = [];

    /// <summary>The music at <paramref name="t"/> seconds (clamped to the song). Band values are interpolated between analysis frames.
    /// <see cref="MusicFrame.Beat"/> and <see cref="MusicFrame.Onset"/> are set only within one analysis frame (10 ms at
    /// 100 frames per second) either side of the event: playback at 15 or 30 frames per second steps over most of them.
    /// To act on every beat, use <see cref="BeatsBetween"/> / <see cref="OnsetsBetween"/> (or <see cref="MusicFrame.BeatPulse"/>, which fades slowly).</summary>
    public MusicFrame At(double t)
    {
        t = double.IsNaN(t) ? 0 : Math.Clamp(t, 0, Math.Max(0, Duration));
        double f = t * FrameRate;
        int i = (int)f;
        float frac = (float)(f - i);
        double frame = 1 / FrameRate;

        int last = LastAtOrBefore(Beats, t);
        float pulse = last < 0 ? 0f : (float)Math.Exp(-(t - Beats[last]) / 0.15);
        return new MusicFrame(Lerp(Bass, i, frac), Lerp(Mid, i, frac), Lerp(Treble, i, frac), Lerp(Level, i, frac),
            pulse, Near(Beats, t, frame), Near(Onsets, t, frame));
    }

    /// <summary>The beats later than <paramref name="t0"/> and no later than <paramref name="t1"/>, ascending. Ask with the
    /// previous and the current frame time and every beat turns up in exactly one frame, however far apart the frames are.</summary>
    public IReadOnlyList<double> BeatsBetween(double t0, double t1) => Between(Beats, t0, t1);

    /// <summary>The onsets later than <paramref name="t0"/> and no later than <paramref name="t1"/>; see <see cref="BeatsBetween"/>.</summary>
    public IReadOnlyList<double> OnsetsBetween(double t0, double t1) => Between(Onsets, t0, t1);

    static ArraySegment<double> Between(double[] times, double t0, double t1)
    {
        if (!(t1 > t0)) return ArraySegment<double>.Empty; // also for NaN
        int from = LastAtOrBefore(times, t0) + 1, to = LastAtOrBefore(times, t1) + 1;
        return new ArraySegment<double>(times, from, to - from);
    }

    static float Lerp(float[] v, int i, float frac)
    {
        if (v.Length == 0) return 0f;
        if (i >= v.Length - 1) return v[^1];
        return v[i] + (v[i + 1] - v[i]) * frac;
    }

    /// <summary>Index of the last time ≤ <paramref name="t"/>, or -1.</summary>
    static int LastAtOrBefore(double[] times, double t)
    {
        int i = Array.BinarySearch(times, t);
        return i >= 0 ? i : ~i - 1;
    }

    static bool Near(double[] times, double t, double tolerance)
    {
        int i = LastAtOrBefore(times, t);
        tolerance += 1e-9;
        return (i >= 0 && t - times[i] <= tolerance) || (i + 1 < times.Length && times[i + 1] - t <= tolerance);
    }
}

/// <summary>Persists a <see cref="MusicAnalysis"/> as JSON, so a song is only analysed once.</summary>
public static class MusicAnalysisStore
{
    /// <summary>Saved through <see cref="LightShow.Core.AtomicFile"/>, so a crash mid-save cannot leave a half-written file.</summary>
    public static void Save(MusicAnalysis a, string path) => LightShow.Core.AtomicFile.WriteAllText(path, JsonSerializer.Serialize(a));

    /// <exception cref="InvalidDataException">The file is not a music analysis this version can read.</exception>
    public static MusicAnalysis Load(string path)
    {
        MusicAnalysis? a;
        try { a = JsonSerializer.Deserialize<MusicAnalysis>(File.ReadAllText(path)); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { throw new InvalidDataException($"'{path}' is not a music analysis: {e.Message}", e); }

        if (a == null) throw new InvalidDataException($"'{path}' does not contain a music analysis.");
        if (a.Version != 1)
            throw new InvalidDataException($"'{path}' is music analysis version {a.Version}; this program reads version 1. Analyse the song again.");
        if (a.Bass == null || a.Mid == null || a.Treble == null || a.Level == null || a.Beats == null || a.Onsets == null || a.WaveformPeaks == null
            || !(a.FrameRate > 0) || !double.IsFinite(a.FrameRate))
            throw new InvalidDataException($"'{path}' is a damaged music analysis. Analyse the song again.");
        return a;
    }
}
