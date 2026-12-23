using MathNet.Numerics;
using MathNet.Numerics.IntegralTransforms;

namespace LightShow.Effects;

/// <summary>Analyses a whole song once: band levels, onsets, tempo and beats.</summary>
public static class MusicAnalyzer
{
    /// <summary>Analysis frames per second aimed for; the real rate is sampleRate / hop, as the hop is a whole number of samples.</summary>
    const int NominalFrameRate = 100;
    const int PeaksPerSecond = 200;

    /// <summary>A band quieter than this fraction of the loudest band is not stretched to full scale (it is leakage or hiss, not music).</summary>
    const float BandFloor = 0.05f;

    /// <summary>Onset threshold: local median + this many local MADs (plus a small share of the global maximum).</summary>
    const float OnsetK = 3f;

    /// <summary>The beat period must explain at least this share of the onset envelope's variance, else the song has no tempo.</summary>
    const double MinTempoClarity = 0.1;

    /// <summary>How strongly the beat tracker sticks to the tempo (Ellis 2007).</summary>
    const double Tightness = 100;

    /// <param name="mono">Mono samples in [-1, 1].</param>
    public static MusicAnalysis Analyze(ReadOnlySpan<float> mono, int sampleRate)
    {
        int hop = sampleRate / NominalFrameRate;
        ArgumentOutOfRangeException.ThrowIfLessThan(hop, 1, nameof(sampleRate));

        double frameRate = (double)sampleRate / hop;

        // 2048 samples at 44.1/48 kHz. Other rates get the power of two nearest the same 46 ms: a window that is longer
        // in time smears every onset further ahead of the sound (the same 2048 at 22.05 kHz put beats over 30 ms early).
        int window = 1 << Math.Clamp((int)Math.Round(Math.Log2(sampleRate * 2048.0 / 44100)), 6, 16);

        // Own copy: the frames are analysed in parallel (a span cannot go there), and NaN/infinity become silence.
        float[] samples = mono.ToArray();
        for (int i = 0; i < samples.Length; i++)
            if (!float.IsFinite(samples[i])) samples[i] = 0f;

        int n = samples.Length / hop + 1;
        float[] bass = new float[n], mid = new float[n], treble = new float[n], level = new float[n], flux = new float[n];
        Spectra(samples, sampleRate, hop, window, bass, mid, treble, level, flux);

        float loudest = Math.Max(Percentile98(bass), Math.Max(Percentile98(mid), Percentile98(treble)));
        Normalize(bass, loudest * BandFloor);
        Normalize(mid, loudest * BandFloor);
        Normalize(treble, loudest * BandFloor);
        Normalize(level, 0);

        var analysis = new MusicAnalysis
        {
            FrameRate = frameRate,
            Duration = (double)samples.Length / sampleRate,
            Bass = bass, Mid = mid, Treble = treble, Level = level,
            WaveformPeaks = Peaks(samples, sampleRate),
        };

        if (flux.Max() <= 1e-6f) return analysis; // silence
        analysis.Onsets = [.. Onsets(flux, frameRate).Select(i => i / frameRate)];

        double period = BeatPeriod(flux, frameRate);
        if (period > 0)
        {
            analysis.Tempo = 60.0 * frameRate / period;
            analysis.Beats = [.. Beats(flux, period).Select(i => i / frameRate)];
        }
        return analysis;
    }

    /// <summary>STFT: frame <c>i</c> is centred on sample <c>i * hop</c>. Fills raw band amplitudes and the spectral flux.</summary>
    static void Spectra(float[] samples, int sampleRate, int hop, int window, float[] bass, float[] mid, float[] treble, float[] level, float[] flux)
    {
        double[] hann = Window.HannPeriodic(window);
        double hzPerBin = (double)sampleRate / window;
        int bin20 = Math.Max(1, (int)Math.Ceiling(20 / hzPerBin));
        int bin150 = Math.Min(window / 2, (int)Math.Ceiling(150 / hzPerBin));
        int bin2000 = Math.Min(window / 2, (int)Math.Ceiling(2000 / hzPerBin));

        // The FFTs are nearly all of the work, so chunks of frames run in parallel. Each chunk starts one frame early
        // to have a previous spectrum for the flux, which keeps the result independent of how the chunks are scheduled.
        const int Chunk = 256;
        Parallel.For(0, (bass.Length + Chunk - 1) / Chunk, chunk =>
        {
            var buffer = new Complex32[window];
            float[] mag = new float[window / 2], prev = new float[window / 2];
            int first = chunk * Chunk, end = Math.Min(bass.Length, first + Chunk);

            for (int i = Math.Max(0, first - 1); i < end; i++)
            {
                int start = i * hop - window / 2;
                for (int k = 0; k < window; k++)
                {
                    int s = start + k;
                    buffer[k] = s >= 0 && s < samples.Length ? new Complex32(samples[s] * (float)hann[k], 0) : Complex32.Zero;
                }
                Fourier.Forward(buffer, FourierOptions.NoScaling);

                double b = 0, m = 0, t = 0;
                float rise = 0;
                for (int k = bin20; k < window / 2; k++)
                {
                    float power = buffer[k].MagnitudeSquared;
                    if (k < bin150) b += power;
                    else if (k < bin2000) m += power;
                    else t += power;

                    // Square-root compression keeps loud bass from drowning out everything else.
                    mag[k] = MathF.Sqrt(MathF.Sqrt(power));
                    if (mag[k] > prev[k]) rise += mag[k] - prev[k];
                }
                (mag, prev) = (prev, mag);
                if (i < first) continue; // only here to provide prev

                bass[i] = (float)Math.Sqrt(b);
                mid[i] = (float)Math.Sqrt(m);
                treble[i] = (float)Math.Sqrt(t);
                level[i] = (float)Math.Sqrt(b + m + t);
                flux[i] = i == 0 ? 0 : rise; // nothing before frame 0 to rise from, so an onset at t = 0 goes undetected
            }
        });
    }

    static float Percentile98(float[] v)
    {
        float[] sorted = [.. v];
        Array.Sort(sorted);
        return sorted[(int)(0.98 * (sorted.Length - 1))];
    }

    /// <summary>Scales to 0..1 by the 98th percentile (but by no less than <paramref name="floor"/>). All zeros if there is nothing to scale.</summary>
    static void Normalize(float[] v, float floor)
    {
        float scale = Math.Max(Percentile98(v), floor);
        for (int i = 0; i < v.Length; i++)
            v[i] = scale > 1e-6f ? Math.Min(1f, v[i] / scale) : 0f;
    }

    static float[] Peaks(float[] mono, int sampleRate)
    {
        var peaks = new float[((long)mono.Length * PeaksPerSecond + sampleRate - 1) / sampleRate];
        for (int i = 0; i < mono.Length; i++)
        {
            long p = (long)i * PeaksPerSecond / sampleRate;
            float a = Math.Min(1f, Math.Abs(mono[i]));
            if (a > peaks[p]) peaks[p] = a;
        }
        return peaks;
    }

    /// <summary>Frames where the flux peaks (within ±30 ms) above its surroundings (±0.5 s): median + k·MAD.</summary>
    static List<int> Onsets(float[] flux, double frameRate)
    {
        int Reach = (int)Math.Round(0.03 * frameRate), Surround = (int)Math.Round(0.5 * frameRate);
        float floor = 0.05f * flux.Max();
        var onsets = new List<int>();
        var local = new float[2 * Surround + 1];

        for (int i = 1; i < flux.Length; i++)
        {
            if (flux[i] <= floor) continue;
            bool peak = true;
            for (int j = Math.Max(0, i - Reach); j <= Math.Min(flux.Length - 1, i + Reach) && peak; j++)
                peak = j == i || (j < i ? flux[j] < flux[i] : flux[j] <= flux[i]);
            if (!peak) continue;

            int from = Math.Max(0, i - Surround), count = Math.Min(flux.Length, i + Surround + 1) - from;
            var span = local.AsSpan(0, count);
            flux.AsSpan(from, count).CopyTo(span);
            span.Sort();
            float median = span[count / 2];
            for (int j = 0; j < count; j++) span[j] = Math.Abs(span[j] - median);
            span.Sort();
            if (flux[i] > median + OnsetK * span[count / 2] + floor) onsets.Add(i);
        }
        return onsets;
    }

    /// <summary>Beat period in frames from the autocorrelation of the onset envelope (60–200 BPM), or 0 if no lag stands out.</summary>
    static double BeatPeriod(float[] flux, double frameRate)
    {
        int n = flux.Length;
        int minLag = (int)Math.Ceiling(60 * frameRate / 200), maxLag = Math.Min((int)(60 * frameRate / 60), n / 2);
        if (maxLag < minLag) return 0;

        float mean = flux.Average();
        double Correlation(int lag)
        {
            double sum = 0;
            for (int i = lag; i < n; i++) sum += (flux[i] - mean) * (flux[i - lag] - mean);
            return sum / (n - lag);
        }

        double zero = Correlation(0);
        if (zero <= 0) return 0;

        // Half and double tempo correlate about as well as the real one: prefer whichever is nearest 120 BPM.
        var r = new double[maxLag + 2];
        int best = -1;
        double bestScore = 0;
        for (int lag = minLag - 1; lag <= maxLag + 1 && lag < n; lag++)
        {
            r[lag] = Correlation(lag);
            if (lag < minLag || lag > maxLag) continue;
            double octaves = Math.Log2(60 * frameRate / lag / 120);
            double score = r[lag] * Math.Exp(-0.5 * octaves * octaves);
            if (score > bestScore) (best, bestScore) = (lag, score);
        }
        if (best < 0 || r[best] / zero < MinTempoClarity) return 0;

        // Parabola through the peak and its neighbours: sub-frame period.
        double left = r[best - 1], right = r[best + 1], bend = left - 2 * r[best] + right;
        return bend < 0 ? best + Math.Clamp(0.5 * (left - right) / bend, -0.5, 0.5) : best;
    }

    /// <summary>
    /// Dynamic-programming beat tracker (Ellis, "Beat Tracking by Dynamic Programming", 2007): the beat sequence that
    /// collects the most onset strength while keeping its spacing near <paramref name="period"/>.
    /// </summary>
    static List<int> Beats(float[] flux, double period)
    {
        int n = flux.Length;
        float mean = flux.Average();
        double std = Math.Sqrt(flux.Average(v => (v - mean) * (v - mean)));
        if (std <= 0) return [];

        var score = new double[n];
        var previous = new int[n];
        int nearest = (int)Math.Round(period / 2), farthest = (int)Math.Round(period * 2);
        var penalty = new double[farthest + 1];
        for (int gap = nearest; gap <= farthest; gap++)
            penalty[gap] = Tightness * Math.Pow(Math.Log(gap / period), 2);

        for (int i = 0; i < n; i++)
        {
            // A beat only chains to an earlier one that is worth it; otherwise the sequence starts here.
            double best = 0;
            previous[i] = -1;
            for (int gap = nearest; gap <= farthest && gap <= i; gap++)
            {
                double candidate = score[i - gap] - penalty[gap];
                if (candidate > best) (best, previous[i]) = (candidate, i - gap);
            }
            score[i] = flux[i] / std + best;
        }

        // End on the best beat near the end; the earliest wins a tie, so beats are not continued into silence.
        int end = Math.Max(0, n - farthest);
        for (int i = end + 1; i < n; i++)
            if (score[i] > score[end]) end = i;

        var beats = new List<int>();
        for (int i = end; i >= 0; i = previous[i]) beats.Add(i);
        beats.Reverse();
        return beats;
    }
}
