using System.Diagnostics;

namespace LightShow.Effects.Tests;

public class MusicTests
{
    const int Rate = 44100;

    static float[] Sine(double hz, double seconds, float amp = 0.5f)
    {
        var s = new float[(int)(seconds * Rate)];
        for (int i = 0; i < s.Length; i++) s[i] = amp * MathF.Sin((float)(2 * Math.PI * hz * i / Rate));
        return s;
    }

    /// <summary>Silence with a 5 ms decaying 1 kHz burst every <paramref name="interval"/> seconds, starting at t = 0.</summary>
    static float[] Clicks(double seconds, double interval, float[]? onto = null, int rate = Rate)
    {
        var s = onto ?? new float[(int)(seconds * rate)];
        for (int k = 0; ; k++)
        {
            int start = (int)Math.Round(k * interval * rate);
            if (start >= s.Length) break;
            for (int i = 0; i < 220 && start + i < s.Length; i++)
                s[start + i] += 0.9f * MathF.Exp(-i / 60f) * MathF.Sin((float)(2 * Math.PI * 1000 * i / rate));
        }
        return s;
    }

    static void AssertFinite(MusicAnalysis a)
    {
        foreach (var band in new[] { a.Bass, a.Mid, a.Treble, a.Level, a.WaveformPeaks })
            Assert.All(band, v => Assert.InRange(v, 0f, 1f));
        Assert.True(double.IsFinite(a.Tempo) && double.IsFinite(a.Duration));
    }

    [Fact]
    public void ClickTrack120_TempoAndBeats()
    {
        var a = MusicAnalyzer.Analyze(Clicks(10, 0.5), Rate);

        Assert.InRange(a.Tempo, 118, 122);
        Assert.InRange(a.Beats.Length, 18, 22);
        int good = a.Beats.Count(b => Math.Abs(b - Math.Round(b / 0.5) * 0.5) <= 0.030 && b < 9.75);
        Assert.True(good >= 0.9 * a.Beats.Length, $"{good}/{a.Beats.Length} beats on a click");
        double worst = a.Beats.Max(b => Math.Abs(b - Math.Round(b / 0.5) * 0.5));
        TestContext.Current.TestOutputHelper?.WriteLine($"tempo {a.Tempo:F2}, {good}/{a.Beats.Length} beats on a click, worst {worst * 1000:F0} ms, {a.Onsets.Length} onsets");
        Assert.InRange(a.Onsets.Length, 19, 21);
        Assert.Equal(10, a.Duration, 3);
        Assert.Equal(100, a.FrameRate);
        Assert.Equal(1001, a.Bass.Length);
        Assert.Equal(2000, a.WaveformPeaks.Length);
        AssertFinite(a);
    }

    [Fact]
    public void Sine60_IsBass()
    {
        var a = MusicAnalyzer.Analyze(Sine(60, 5), Rate);
        Assert.True(a.Bass.Average() > 0.5);
        Assert.True(a.Bass.Average() > 5 * a.Mid.Average(), $"bass {a.Bass.Average()} mid {a.Mid.Average()}");
        Assert.True(a.Bass.Average() > 5 * a.Treble.Average());
        TestContext.Current.TestOutputHelper?.WriteLine($"bass {a.Bass.Average()} mid {a.Mid.Average()} treble {a.Treble.Average()} tempo {a.Tempo}");
    }

    [Fact]
    public void Sine5k_IsTreble()
    {
        var a = MusicAnalyzer.Analyze(Sine(5000, 5), Rate);
        Assert.True(a.Treble.Average() > 0.5);
        Assert.True(a.Treble.Average() > 5 * a.Mid.Average(), $"treble {a.Treble.Average()} mid {a.Mid.Average()}");
        Assert.True(a.Treble.Average() > 5 * a.Bass.Average());
        TestContext.Current.TestOutputHelper?.WriteLine($"treble {a.Treble.Average()} mid {a.Mid.Average()} bass {a.Bass.Average()} tempo {a.Tempo}");
    }

    [Fact]
    public void Silence_NoNaN()
    {
        var a = MusicAnalyzer.Analyze(new float[5 * Rate], Rate);
        AssertFinite(a);
        Assert.All(a.Level, v => Assert.Equal(0f, v));
        Assert.All(a.Bass, v => Assert.Equal(0f, v));
        Assert.Equal(0, a.Tempo);
        Assert.Empty(a.Beats);
        Assert.Empty(a.Onsets);
        Assert.Equal(MusicFrame.Silent, a.At(2.5));
    }

    [Fact]
    public void Short_1s_NoThrow()
    {
        AssertFinite(MusicAnalyzer.Analyze(Clicks(1, 0.5), Rate));
        AssertFinite(MusicAnalyzer.Analyze(Sine(440, 0.01), Rate));
        var empty = MusicAnalyzer.Analyze([], Rate);
        AssertFinite(empty);
        Assert.Equal(MusicFrame.Silent, empty.At(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => MusicAnalyzer.Analyze(new float[10], 0));
    }

    [Fact]
    public void At_BeatPulse_DecaysAfterBeat()
    {
        var a = MusicAnalyzer.Analyze(Clicks(10, 0.5), Rate);
        double b = a.Beats[3];

        Assert.Equal(1f, a.At(b).BeatPulse, 3);
        Assert.True(a.At(b).Beat);
        Assert.True(a.At(b + 0.009).Beat);
        Assert.True(a.At(b - 0.009).Beat);
        Assert.False(a.At(b + 0.25).Beat);
        Assert.Equal(MathF.Exp(-1), a.At(b + 0.15).BeatPulse, 3);
        Assert.True(a.At(b + 0.3).BeatPulse < a.At(b + 0.15).BeatPulse);
        Assert.Equal(0f, a.At(a.Beats[0] - 0.005).BeatPulse);
        Assert.True(a.At(a.Onsets[2]).Onset);

        // Out-of-range times clamp instead of throwing.
        Assert.Equal(a.At(0), a.At(-5));
        Assert.Equal(a.At(a.Duration), a.At(1e9));
    }

    [Fact]
    public void At_InterpolatesBetweenFrames()
    {
        var a = new MusicAnalysis { Duration = 1, Bass = [0f, 1f], Mid = [1f, 0f], Treble = [0f, 0f], Level = [0.5f, 0.5f] };
        var f = a.At(0.005);
        Assert.Equal(0.5f, f.Bass, 4);
        Assert.Equal(0.5f, f.Mid, 4);
        Assert.Equal(0.5f, f.Level, 4);
        Assert.Equal(1f, a.At(0.5).Bass); // past the last frame: holds it
    }

    [Fact]
    public void Store_RoundTrip()
    {
        var a = MusicAnalyzer.Analyze(Clicks(3, 0.5, Sine(60, 3, 0.2f)), Rate);
        string path = Path.Combine(Path.GetTempPath(), $"music-{Guid.NewGuid():N}.json");
        try
        {
            MusicAnalysisStore.Save(a, path);
            MusicAnalysisStore.Save(a, path); // overwrites
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Contains("\"Version\":1", File.ReadAllText(path));

            var b = MusicAnalysisStore.Load(path);
            Assert.Equal(a.Bass, b.Bass);
            Assert.Equal(a.Mid, b.Mid);
            Assert.Equal(a.Treble, b.Treble);
            Assert.Equal(a.Level, b.Level);
            Assert.Equal(a.WaveformPeaks, b.WaveformPeaks);
            Assert.Equal(a.Beats, b.Beats);
            Assert.Equal(a.Onsets, b.Onsets);
            Assert.Equal(a.Tempo, b.Tempo);
            Assert.Equal(a.Duration, b.Duration);
            Assert.Equal(a.FrameRate, b.FrameRate);
            Assert.Equal(a.At(1.234), b.At(1.234));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Analyze_60s_IsFast()
    {
        var mix = Clicks(60, 60.0 / 128, Sine(80, 60, 0.3f));
        var sw = Stopwatch.StartNew();
        var a = MusicAnalyzer.Analyze(mix, Rate);
        sw.Stop();

        Assert.True(sw.Elapsed.TotalSeconds < 2, $"took {sw.Elapsed.TotalSeconds:F2} s");
        Assert.InRange(a.Tempo, 126, 130);
        TestContext.Current.TestOutputHelper?.WriteLine($"60 s analysed in {sw.Elapsed.TotalMilliseconds:F0} ms, tempo {a.Tempo:F2}");
    }

    /// <summary>22050 / 100 is not a whole number of samples: the frame rate must be the real one or times drift.</summary>
    [Fact]
    public void ClickTrack_22050Hz_NoDriftOver60s()
    {
        var a = MusicAnalyzer.Analyze(Clicks(60, 0.5, rate: 22050), 22050);

        Assert.Equal(22050.0 / 220, a.FrameRate);
        Assert.InRange(a.Tempo, 118, 122);
        Assert.InRange(a.Beats.Length, 117, 121);
        Assert.InRange(a.Beats[^1], 59.4, 59.6);
        double worst = a.Beats.Max(b => Math.Abs(b - Math.Round(b / 0.5) * 0.5));
        Assert.True(worst <= 0.030, $"worst beat is {worst * 1000:F0} ms off; first {string.Join(" ", a.Beats.Take(6).Select(b => $"{b:F3}"))} last {string.Join(" ", a.Beats.TakeLast(6).Select(b => $"{b:F3}"))}");
        double worstOnset = a.Onsets.Max(o => Math.Abs(o - Math.Round(o / 0.5) * 0.5));
        Assert.True(worstOnset <= 0.030, $"worst onset is {worstOnset * 1000:F0} ms off");
        Assert.Equal(12000, a.WaveformPeaks.Length);
        Assert.InRange(a.Bass.Length, (int)(60 * a.FrameRate), (int)(60 * a.FrameRate) + 1);
        Assert.True(a.At(a.Beats[^1]).Beat);
        TestContext.Current.TestOutputHelper?.WriteLine($"22050 Hz: tempo {a.Tempo:F2}, {a.Beats.Length} beats, worst {worst * 1000:F1} ms, last {a.Beats[^1]:F3}");
    }

    [Fact]
    public void NonFiniteSamples_AreSilence()
    {
        var s = Clicks(3, 0.5, Sine(60, 3, 0.2f));
        s[40000] = float.NaN;
        s[50000] = float.PositiveInfinity;
        var a = MusicAnalyzer.Analyze(s, Rate);

        AssertFinite(a);
        Assert.All(a.Beats.Concat(a.Onsets), t => Assert.True(double.IsFinite(t)));
        string path = Path.Combine(Path.GetTempPath(), $"music-{Guid.NewGuid():N}.json");
        try { MusicAnalysisStore.Save(a, path); Assert.Equal(a.Level, MusicAnalysisStore.Load(path).Level); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("{\"Version\":2,\"Bass\":[],\"Mid\":[],\"Treble\":[],\"Level\":[],\"Beats\":[],\"Onsets\":[],\"WaveformPeaks\":[]}")]
    [InlineData("{\"Version\":1,\"Bass\":null}")]
    [InlineData("{\"Version\":1,\"Beats\":null}")]
    [InlineData("{\"Version\":1,\"FrameRate\":0}")]
    [InlineData("null")]
    public void Load_RejectsBadFiles(string json)
    {
        string path = Path.Combine(Path.GetTempPath(), $"music-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            Assert.Throws<InvalidDataException>(() => MusicAnalysisStore.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Analyze_Twice_SameResult()
    {
        var mix = Clicks(20, 60.0 / 128, Sine(80, 20, 0.3f));
        MusicAnalysis a = MusicAnalyzer.Analyze(mix, Rate), b = MusicAnalyzer.Analyze(mix, Rate);

        Assert.Equal(a.Bass, b.Bass);
        Assert.Equal(a.Mid, b.Mid);
        Assert.Equal(a.Treble, b.Treble);
        Assert.Equal(a.Level, b.Level);
        Assert.Equal(a.WaveformPeaks, b.WaveformPeaks);
        Assert.Equal(a.Beats, b.Beats);
        Assert.Equal(a.Onsets, b.Onsets);
        Assert.Equal(a.Tempo, b.Tempo);
    }
}
