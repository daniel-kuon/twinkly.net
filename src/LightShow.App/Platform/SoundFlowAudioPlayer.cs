using System.Diagnostics;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Providers;
using SoundFlow.Structs;

namespace LightShow.App.Platform;

/// <summary><see cref="IAudioPlayer"/> on SoundFlow (miniaudio): Windows, Linux and Android. Nothing native is loaded
/// before the first use, so creating one never fails.</summary>
public sealed class SoundFlowAudioPlayer : IAudioPlayer
{
    /// <summary>Names the device the sound comes out of, set by a platform head where miniaudio only knows "the
    /// default device" (Android); null = the system's default playback device as miniaudio lists it.</summary>
    public static Func<string?>? PlatformOutputName { get; set; }

    private static readonly AudioFormat Format = AudioFormat.DvdHq;
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    private readonly Lock _sync = new();
    private MiniAudioEngine? _engine;
    private AudioPlaybackDevice? _device;
    private SoundPlayer? _player;
    private StreamDataProvider? _provider;
    private Stream? _stream;
    private Timer? _poll;
    private string? _deviceName;
    private long _stamp;   // when _base was the position; 0 = not playing
    private double _base;

    public event Action? DeviceChanged;

    public void Load(Stream audio, bool loop = false)
    {
        lock (_sync)
        {
            Unload();
            _stream = audio;
            try
            {
                var engine = Engine();
                if (_device == null)
                {
                    // No device named: the system's default one, which miniaudio follows when the default changes.
                    try { _device = engine.InitializePlaybackDevice(null, Format); }
                    catch (Exception e) { throw new InvalidOperationException($"No audio output could be opened. Is a speaker or headphone connected? ({e.Message})", e); }
                    _device.Start();
                }
                _provider = new StreamDataProvider(engine, Format, audio);
                _player = new SoundPlayer(engine, Format, _provider) { IsLooping = loop };
                _device.MasterMixer.AddComponent(_player);
            }
            catch
            {
                Unload();
                throw;
            }
        }
    }

    public void Play()
    {
        lock (_sync) _player?.Play();
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_player?.State == PlaybackState.Playing) _player.Pause();
            _stamp = 0;
        }
    }

    public void Seek(double seconds)
    {
        lock (_sync)
        {
            _player?.Seek((float)Math.Clamp(seconds, 0, DurationSeconds));
            _stamp = 0;
        }
    }

    public bool IsPlaying
    {
        get { lock (_sync) return _player?.State == PlaybackState.Playing; }
    }

    public double DurationSeconds
    {
        get { lock (_sync) return _player?.Duration ?? 0; }
    }

    /// <summary>The player's own position moves in steps of one audio buffer (about 20 ms); in between, a stopwatch
    /// carries it on.</summary>
    // ponytail: the estimate is held within 50 ms above the player's position and snaps back when it leaves that
    // band, so a stopwatch running faster than the sound card shows as one small step back every few minutes.
    // Slew the rate instead if that is ever seen.
    public double PositionSeconds
    {
        get
        {
            lock (_sync)
            {
                if (_player == null) return 0;
                double raw = _player.Time;
                if (_player.State != PlaybackState.Playing)
                {
                    _stamp = 0;
                    return raw;
                }
                long now = Stopwatch.GetTimestamp();
                double estimate = _stamp == 0 ? double.NaN : _base + Stopwatch.GetElapsedTime(_stamp, now).TotalSeconds;
                if (!(estimate >= raw && estimate <= raw + 0.05)) // also at the start, after a seek and on a loop's wrap
                {
                    _base = estimate = raw;
                    _stamp = now;
                }
                return estimate;
            }
        }
    }

    public string? OutputDeviceName
    {
        get
        {
            try
            {
                lock (_sync) return _deviceName ??= CurrentDevice();
            }
            catch (Exception)
            {
                return null; // no audio on this machine
            }
        }
    }

    public (float[] Mono, int SampleRate) DecodeMono(Stream audio, Action<double>? progress = null, CancellationToken ct = default)
    {
        MiniAudioEngine engine;
        lock (_sync) engine = Engine();
        var decoder = engine.CreateDecoder(audio, out var format);
        try
        {
            int channels = Math.Max(1, format.Channels);
            long total = decoder.Length; // samples over all channels; 0 if the format does not say
            var mono = new List<float>(total > 0 ? (int)Math.Min(total / channels, int.MaxValue / 8) : 1 << 20);
            var block = new float[channels * 16384];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = decoder.Decode(block);
                if (n <= 0) break;
                for (int i = 0; i + channels <= n; i += channels)
                {
                    float sum = 0;
                    for (int c = 0; c < channels; c++) sum += block[i + c];
                    mono.Add(sum / channels);
                }
                if (total > 0) progress?.Invoke(Math.Min(1, (double)mono.Count * channels / total));
            }
            return ([.. mono], format.SampleRate);
        }
        finally
        {
            (decoder as IDisposable)?.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _poll?.Dispose();
            Unload();
            _device?.Dispose();
            _engine?.Dispose();
            _device = null;
            _engine = null;
        }
    }

    /// <summary>Under <see cref="_sync"/>.</summary>
    private MiniAudioEngine Engine()
    {
        if (_engine != null) return _engine;
        _engine = new MiniAudioEngine();
        _poll = new Timer(_ => Poll(), null, PollEvery, PollEvery);
        return _engine;
    }

    /// <summary>Under <see cref="_sync"/>.</summary>
    private void Unload()
    {
        if (_player != null)
        {
            _device?.MasterMixer.RemoveComponent(_player);
            _player.Dispose();
        }
        _provider?.Dispose();
        _stream?.Dispose();
        _player = null;
        _provider = null;
        _stream = null;
        _stamp = 0;
    }

    /// <summary>Under <see cref="_sync"/>.</summary>
    private string? CurrentDevice()
    {
        if (PlatformOutputName is { } platform) return platform();
        var engine = Engine();
        engine.UpdateAudioDevicesInfo();
        var devices = engine.PlaybackDevices;
        foreach (var d in devices)
            if (d.IsDefault) return d.Name;
        return devices.Length > 0 ? devices[0].Name : null;
    }

    // ponytail: asked every two seconds; neither miniaudio nor SoundFlow reports a change of the default device.
    private void Poll()
    {
        try
        {
            lock (_sync)
            {
                if (_engine == null) return; // disposed
                string? now = CurrentDevice();
                if (now == _deviceName) return;
                _deviceName = now;
            }
            DeviceChanged?.Invoke();
        }
        catch (Exception) { /* the list could not be read this time */ }
    }
}
