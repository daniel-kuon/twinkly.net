using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LightShow.App.Controls;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;
using LightShow.App.Views;
using Microsoft.Extensions.Time.Testing;

namespace LightShow.App.Tests;

public sealed class MusicTests : IDisposable
{
    private const int Leds = 8;

    /// <summary>Plays nothing; the test says where the music is and which device it comes out of.</summary>
    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public double PositionSeconds { get; set; }
        public double DurationSeconds { get; set; } = 10;
        public bool IsPlaying { get; private set; }
        public string? OutputDeviceName { get; set; } = "Speakers";
        public event Action? DeviceChanged;
        public int Loads, Decodes;
        public bool Loop;

        public void Load(Stream audio, bool loop = false)
        {
            audio.Dispose();
            Loads++;
            Loop = loop;
            IsPlaying = false;
            PositionSeconds = 0;
        }

        public string? PlayFails;
        public void Play() => IsPlaying = PlayFails == null ? true : throw new InvalidOperationException(PlayFails);
        public void Pause() => IsPlaying = false;
        public void Seek(double seconds) => PositionSeconds = seconds;

        /// <summary>Whatever the file holds: ten seconds with a click every half second.</summary>
        public (float[] Mono, int SampleRate) DecodeMono(Stream audio, Action<double>? progress = null, CancellationToken ct = default)
        {
            Decodes++;
            const int rate = 22050;
            var mono = new float[rate * 10];
            for (int click = rate / 4; click < mono.Length; click += rate / 2)
                for (int i = 0; i < 400; i++)
                    mono[click + i] = MathF.Sin(i * 0.5f) * (1 - i / 400f);
            progress?.Invoke(1);
            return (mono, rate);
        }

        public void SwitchTo(string? device)
        {
            OutputDeviceName = device;
            DeviceChanged?.Invoke();
        }

        public void Dispose() { }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-music-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _workspace;
    private readonly AppSettings _settings = new();
    private readonly FakeAudioPlayer _player = new();
    private readonly FakeTimeProvider _time = new();
    private readonly VirtualDevice _device = new("dev", Leds);
    private readonly OutputEngine _engine;
    private readonly List<Rgb[]> _frames = [];
    private readonly string _song;

    public MusicTests()
    {
        _workspace = Workspace.Open(_root);
        _engine = new OutputEngine(new DeviceSession((_, _) => _device, _time), _time, a => a());
        _engine.FrameRendered += f => { lock (_frames) _frames.Add(f); };
        _workspace.SaveInstallation("tree", Installation.CreateUnscanned([new DeviceInfo("dev", "virtual", "dev", "dev", Leds, ColorFormat.Rgb)]));
        _song = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(_song, [1, 2, 3]);
    }

    public void Dispose()
    {
        _engine.StopAsync().Wait(TimeSpan.FromSeconds(10));
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private CalibrationViewModel Calibration() => new(_workspace, _settings, _player, _engine, a => a());
    private MusicViewModel Music(CalibrationViewModel? calibration = null) =>
        new(_workspace, _settings, _player, _engine, calibration ?? Calibration(), null, a => a());

    private int Rendered { get { lock (_frames) return _frames.Count; } }

    [Theory]
    [InlineData(@"\\192.0.2.1\share\song.mp3")]
    [InlineData("//192.0.2.1/share/song.mp3")]
    public async Task Music_on_a_network_share_is_not_opened(string path)
    {
        var vm = Music();

        await vm.LoadAsync(path); // e.g. the music path of a show that came from somewhere else

        Assert.Contains("network share is not opened", vm.Status);
        Assert.Null(vm.FilePath);
        Assert.Equal(0, _player.Decodes);
        Assert.False(vm.IsBusy);
    }

    /// <summary>Lets the engine render one more frame and returns its first LED.</summary>
    private async Task<Rgb> NextFrame()
    {
        int before = Rendered;
        var sw = Stopwatch.StartNew();
        while (Rendered == before)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "No frame was rendered.");
            _time.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        lock (_frames) return _frames[^1][0];
    }

    [Fact]
    public async Task The_analysis_is_kept_so_a_second_load_does_not_analyse_again()
    {
        var music = Music();
        await music.LoadAsync(_song);
        Assert.NotNull(music.Analysis);
        Assert.False(music.IsBusy);
        Assert.Equal(1, _player.Decodes);
        Assert.Single(Directory.GetFiles(_workspace.MusicFolder, "*.analysis.json"));

        await music.LoadAsync(_song);
        var again = Music(); // as after a restart
        await again.LoadAsync(_song);
        Assert.Equal(1, _player.Decodes);
        Assert.Equal(music.Analysis!.Beats, again.Analysis!.Beats);

        File.WriteAllBytes(_song, [4, 5, 6]); // other content: another analysis
        await again.LoadAsync(_song);
        Assert.Equal(2, _player.Decodes);
    }

    [Fact]
    public async Task A_file_that_cannot_be_read_is_reported_and_nothing_is_loaded()
    {
        var music = Music();
        await music.LoadAsync(Path.Combine(_root, "missing.mp3"));
        Assert.Null(music.Analysis);
        Assert.False(music.IsBusy);
        Assert.Contains("missing.mp3", music.Status);
    }

    [Fact]
    public async Task Every_beat_counts_once_at_15_frames_per_second()
    {
        var music = Music();
        await music.LoadAsync(_song);
        var beats = music.Analysis!.Beats;
        Assert.True(beats.Length >= 10, $"The analyser found {beats.Length} beats in the click track.");

        music.PlayPauseCommand.Execute(null);
        int flagged = 0; // what looking at MusicFrame.Beat alone would have caught
        for (int frame = 1; frame / 15.0 <= 10; frame++)
        {
            _player.PositionSeconds = frame / 15.0;
            music.Tick();
            if (music.Analysis.At(music.Position).Beat) flagged++;
        }
        Assert.Equal(beats.Length, music.BeatCount);
        Assert.True(flagged < beats.Length, "The test should step over beats.");

        music.SeekCommand.Execute(2.0); // going back does not count the beats again until they are played again
        music.Tick();
        Assert.Equal(beats.Length, music.BeatCount);
    }

    [Fact]
    public void The_offset_is_saved_for_each_output_device()
    {
        var calibration = Calibration();
        calibration.RefreshDevice();
        Assert.Equal("Speakers", calibration.DeviceName);
        Assert.NotNull(calibration.Hint); // never calibrated
        calibration.OffsetMs = 120;
        calibration.SaveCommand.Execute(null);
        Assert.Null(calibration.Hint);

        _player.SwitchTo("Bluetooth box");
        calibration.OffsetMs = -80;
        calibration.SaveCommand.Execute(null);

        var saved = _workspace.LoadSettings();
        Assert.Equal(120, saved.AudioLatencyMs["Speakers"]);
        Assert.Equal(-80, saved.AudioLatencyMs["Bluetooth box"]);
        Assert.Equal("Bluetooth box", saved.LastCalibratedAudioDevice);
    }

    [Fact]
    public void The_offset_stays_within_half_a_second_and_applies_at_once()
    {
        var calibration = Calibration();
        calibration.OffsetMs = 250;
        Assert.Equal(0.25, _engine.LatencySeconds);
        calibration.OffsetMs = -900;
        Assert.Equal(-500, calibration.OffsetMs);
        Assert.Equal(-0.5, _engine.LatencySeconds);
    }

    [Fact]
    public async Task A_device_change_mid_show_switches_to_that_devices_offset()
    {
        _settings.AudioLatencyMs["Speakers"] = 40;
        _settings.AudioLatencyMs["Bluetooth box"] = 210;
        _settings.LastCalibratedAudioDevice = "Bluetooth box";
        var calibration = Calibration();
        var music = Music(calibration);
        await music.LoadAsync(_song);
        await music.PlayWithLightsCommand.ExecuteAsync(null);
        Assert.True(music.WithLights, music.Status);
        Assert.True(_engine.IsRunning);
        Assert.Equal(0.04, _engine.LatencySeconds);
        Assert.Null(calibration.Hint);
        await NextFrame();

        _player.SwitchTo("Bluetooth box"); // connected while the show plays
        Assert.Equal(210, calibration.OffsetMs);
        Assert.Equal(0.21, _engine.LatencySeconds);
        Assert.Null(calibration.Hint);

        _player.SwitchTo("Car radio"); // never calibrated: the value calibrated last, and a hint
        Assert.Equal("Car radio", calibration.DeviceName);
        Assert.Equal(210, calibration.OffsetMs);
        Assert.Equal(0.21, _engine.LatencySeconds);
        Assert.Contains("Car radio", calibration.Hint);
        Assert.Contains("Bluetooth box", calibration.Hint);

        _player.SwitchTo("Speakers");
        Assert.Equal(0.04, _engine.LatencySeconds);
        Assert.Null(calibration.Hint);

        await music.LeaveAsync(); // leaving pauses the music and switches the lights off
        Assert.False(_engine.IsRunning);
        Assert.False(_player.IsPlaying);
        Assert.False(music.WithLights);
    }

    [Fact]
    public async Task A_show_with_several_timelines_plays_the_one_that_is_picked()
    {
        Timeline Of(string name, Rgb color) => new()
        {
            Name = name, Length = 60, Tracks = [new Track { Clips = [new Clip { Duration = 60, Content = new Solid { Color = color } }] }],
        };
        _workspace.SaveShow("Xmas", new Show { Timelines = [Of("Intro", new Rgb(1, 0, 0)), Of("Finale", new Rgb(0, 0, 1))] });
        var music = Music();
        Assert.False(music.HasTimelineChoice); // the built-in show has nothing to choose
        music.SelectedShow = "Xmas";
        Assert.Equal(["Intro", "Finale"], music.Timelines);
        Assert.Equal("Intro", music.SelectedTimeline); // the first one unless another is picked
        Assert.True(music.HasTimelineChoice);

        music.SelectedTimeline = "Finale";
        music.Refresh(); // coming back to the screen keeps the choice
        Assert.Equal("Finale", music.SelectedTimeline);
        await music.LoadAsync(_song);
        await music.PlayWithLightsCommand.ExecuteAsync(null);
        Assert.True(music.WithLights, music.Status);
        await NextFrame();
        lock (_frames) Assert.Equal(new Rgb(0, 0, 1), _frames[^1][0]);
        await music.LeaveAsync();
    }

    [Fact]
    public async Task Lights_do_not_stay_on_when_the_music_cannot_start()
    {
        var music = Music();
        await music.LoadAsync(_song);
        _player.PlayFails = "No audio output.";
        await music.PlayWithLightsCommand.ExecuteAsync(null);

        Assert.False(music.WithLights);
        Assert.False(music.IsPlaying);
        Assert.False(_engine.IsRunning);
        Assert.Equal("No audio output.", music.Status);
    }

    [Fact]
    public async Task Two_loads_of_one_song_at_the_same_time_both_end_with_its_analysis()
    {
        MusicViewModel a = Music(), b = Music();
        await Task.WhenAll(a.LoadAsync(_song), b.LoadAsync(_song));
        Assert.NotNull(a.Analysis);
        Assert.NotNull(b.Analysis);
        Assert.Single(Directory.GetFiles(_workspace.MusicFolder, "*.analysis.json"));
    }

    [Fact]
    public async Task The_calibration_blinks_the_lights_with_the_beeps_shifted_by_the_offset()
    {
        var calibration = Calibration();
        var inst = _workspace.LoadInstallation("tree");
        await calibration.StartAsync(inst);
        Assert.True(calibration.IsRunning, calibration.Status);
        Assert.True(_player.IsPlaying);
        Assert.True(_player.Loop);

        _player.PositionSeconds = 0.1; // after the high beep
        Assert.Equal(Rgb.White, await NextFrame());
        _player.PositionSeconds = 0.6; // after the low beep
        Assert.Equal(Rgb.Black, await NextFrame());

        calibration.OffsetMs = 200; // the lights 200 ms later: 0.6 s shows what belongs to 0.4 s
        Assert.Equal(Rgb.White, await NextFrame());
        calibration.OffsetMs = -200; // earlier: 0.4 s shows what belongs to 0.6 s
        _player.PositionSeconds = 0.4;
        Assert.Equal(Rgb.Black, await NextFrame());
        _player.PositionSeconds = 0.05; // the loop wrapped; 200 ms later: before the high beep still dark
        calibration.OffsetMs = 200;
        Assert.Equal(Rgb.Black, await NextFrame());

        await calibration.StopAsync();
        Assert.False(calibration.IsRunning);
        Assert.False(_player.IsPlaying);
        Assert.False(_engine.IsRunning);
    }

    [Fact]
    public async Task After_the_calibration_the_song_is_back_in_the_player()
    {
        var music = Music();
        await music.LoadAsync(_song);
        int loads = _player.Loads;

        await music.ToggleCalibrationCommand.ExecuteAsync(null);
        Assert.True(music.Calibration.IsRunning, music.Calibration.Status);
        Assert.True(_player.Loop);
        await music.ToggleCalibrationCommand.ExecuteAsync(null);

        Assert.False(music.Calibration.IsRunning);
        Assert.False(_engine.IsRunning);
        Assert.Equal(loads + 2, _player.Loads); // the beeps, then the song again
        Assert.False(_player.Loop);
    }

    [AvaloniaFact]
    public async Task The_view_shows_the_waveform_and_a_click_on_it_seeks()
    {
        var music = Music();
        await music.LoadAsync(_song);
        var window = new Window { Width = 800, Height = 700, Content = new MusicView { DataContext = music } };
        window.Show();

        var wave = window.GetVisualDescendants().OfType<WaveformView>().Single();
        Assert.Same(music.Analysis!.WaveformPeaks, wave.Peaks);
        Assert.Same(music.Analysis.Beats, wave.Beats);
        Assert.Equal(10, wave.Duration, 1);

        wave.SeekCommand!.Execute(4.0);
        Assert.Equal(4, _player.PositionSeconds);
        Assert.Equal(4, wave.Position);
        window.Close();
    }

    [Fact]
    public void The_beeps_are_one_period_of_wav_with_a_beep_in_each_half()
    {
        byte[] wav = CalibrationViewModel.BeepWav();
        Assert.Equal(44 + 44100 * 2, wav.Length);
        short At(double seconds) => BitConverter.ToInt16(wav, 44 + 2 * (int)(seconds * 44100));
        Assert.Contains(Enumerable.Range(0, 100), i => Math.Abs(At(0.02 + i * 0.0001)) > 5000);
        Assert.Contains(Enumerable.Range(0, 100), i => Math.Abs(At(0.52 + i * 0.0001)) > 5000);
        Assert.Equal(0, At(0.3));
        Assert.Equal(0, At(0.8));
        Assert.True(CalibrationViewModel.LightsOn(0.2) && !CalibrationViewModel.LightsOn(0.7) && !CalibrationViewModel.LightsOn(-0.2));
    }
}
