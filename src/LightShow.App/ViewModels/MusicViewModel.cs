using System.Collections.ObjectModel;
using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Effects;

namespace LightShow.App.ViewModels;

/// <summary>Loads a piece of music, analyses it (once per file: the result is kept in the workspace's music folder
/// under the file's hash), shows and plays it, and plays a show's lights in step with it. Also hosts the latency
/// <see cref="Calibration"/>. No error leaves this class; they end up in <see cref="Status"/>.</summary>
public sealed partial class MusicViewModel : PageViewModel
{
    /// <summary>The choice in <see cref="Shows"/> that needs no saved show: the lights follow beat and spectrum.</summary>
    public const string BuiltInShow = "Built-in: beat and spectrum";

    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly IAudioPlayer _player;
    private readonly OutputEngine _output;
    private readonly IFilePicker? _picker;
    private readonly Action<Action> _post;
    private readonly IAudioDecoder? _decoder;
    private string? _playPath; // what the player reads for FilePath: the file itself, or the WAV copy made of it
    private CancellationTokenSource? _loading;
    private DispatcherTimer? _timer;
    private double _lastPosition;
    private bool _connecting;

    /// <param name="post">Runs an action on the UI thread; tests pass a direct call.</param>
    /// <param name="decoder">Reads what the player cannot (m4a, aac, mp4); without it such files are refused.</param>
    public MusicViewModel(Workspace workspace, AppSettings settings, IAudioPlayer player, OutputEngine output,
        CalibrationViewModel calibration, IFilePicker? picker = null, Action<Action>? post = null, IAudioDecoder? decoder = null) : base("Music")
    {
        _decoder = decoder;
        _workspace = workspace;
        _settings = settings;
        _player = player;
        _output = output;
        _picker = picker;
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        Calibration = calibration;
        player.Volume = Volume / 100;
        calibration.PropertyChanged += (_, e) =>
        {
            // The beeps took the player: give it the song back.
            if (e.PropertyName == nameof(CalibrationViewModel.IsRunning) && !calibration.IsRunning && FilePath != null) LoadPlayer();
        };
        output.StatusChanged += () =>
        {
            if (!WithLights || _connecting) return; // another screen's output, or the engine stopping what played before
            Status = output.StatusText;
            if (output.Status == OutputStatus.Stopped) WithLights = false; // it stopped by itself
        };
        Refresh();
    }

    public CalibrationViewModel Calibration { get; }

    /// <summary>How loud the player plays, in percent (0 to 100); kept in the settings. Shared by every screen that
    /// plays music. Playback only: the analysis reads the file, not what comes out of the speakers.</summary>
    // ponytail: the settings file is written on every step of a drag, like every other setting. Debounce in
    // SettingsService if that shows.
    public double Volume
    {
        get => double.IsNaN(_settings.MusicVolume) ? 100 : Math.Clamp(_settings.MusicVolume, 0, 100);
        set
        {
            value = double.IsNaN(value) ? 100 : Math.Clamp(value, 0, 100);
            if (value == _settings.MusicVolume) return;
            _settings.MusicVolume = value;
            _player.Volume = value / 100;
            OnPropertyChanged();
        }
    }

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }
    /// <summary><see cref="BuiltInShow"/> and the workspace's shows.</summary>
    public ObservableCollection<string> Shows { get; } = [];
    [ObservableProperty] public partial string? SelectedShow { get; set; }
    /// <summary>The timelines of <see cref="SelectedShow"/> by name; empty for the built-in show.</summary>
    public ObservableCollection<string> Timelines { get; } = [];
    /// <summary>The timeline <see cref="PlayWithLightsCommand"/> plays; the show's first one unless another is picked.</summary>
    [ObservableProperty] public partial string? SelectedTimeline { get; set; }
    /// <summary>The show has more than one timeline to choose from.</summary>
    [ObservableProperty] public partial bool HasTimelineChoice { get; private set; }

    partial void OnSelectedShowChanged(string? value) => LoadTimelines();

    private void LoadTimelines()
    {
        string? keep = SelectedTimeline;
        Timelines.Clear();
        if (SelectedShow is { } name && name != BuiltInShow)
            try
            {
                foreach (var t in _workspace.LoadShow(name).Timelines) Timelines.Add(t.Name);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { Status = e.Message; }
        SelectedTimeline = keep != null && Timelines.Contains(keep) ? keep : Timelines.FirstOrDefault();
        HasTimelineChoice = Timelines.Count > 1;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(FileName))] public partial string? FilePath { get; private set; }
    public string? FileName => Path.GetFileName(FilePath);
    [ObservableProperty] public partial MusicAnalysis? Analysis { get; private set; }

    /// <summary>The file is being read or analysed.</summary>
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    /// <summary>0..1 while decoding; analysing has no measure, see <see cref="ProgressUnknown"/>.</summary>
    [ObservableProperty] public partial double Progress { get; private set; }
    [ObservableProperty] public partial bool ProgressUnknown { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Open a music file.";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlayText))] public partial bool IsPlaying { get; private set; }
    public string PlayText => IsPlaying ? "Pause" : "Play";
    /// <summary>The lights follow the music (through the output engine).</summary>
    [ObservableProperty] public partial bool WithLights { get; private set; }

    /// <summary>Seconds into the music, as of the last <see cref="Tick"/>.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TimeText))] public partial double Position { get; private set; }
    public string TimeText => $"{TimeSpan.FromSeconds(Position):m\\:ss} / {TimeSpan.FromSeconds(Analysis?.Duration ?? 0):m\\:ss}";

    // Live meters at the playhead, 0..1.
    [ObservableProperty] public partial double Bass { get; private set; }
    [ObservableProperty] public partial double Mid { get; private set; }
    [ObservableProperty] public partial double Treble { get; private set; }
    [ObservableProperty] public partial double Level { get; private set; }
    [ObservableProperty] public partial double BeatPulse { get; private set; }
    /// <summary>Beats passed while playing since the file was loaded: every beat counts once, however rarely
    /// <see cref="Tick"/> runs.</summary>
    [ObservableProperty] public partial int BeatCount { get; private set; }

    [RelayCommand]
    public void Refresh()
    {
        string? keep = Selected?.Id ?? _settings.LastInstallationId, show = SelectedShow;
        Installations.Clear();
        Shows.Clear();
        Shows.Add(BuiltInShow);
        try
        {
            foreach (var c in InstallationChoice.Load(_workspace)) Installations.Add(c);
            foreach (string name in _workspace.ShowNames()) Shows.Add(name);
        }
        catch (Exception e) { Status = e.Message; }
        Selected = Installations.FirstOrDefault(i => i.Id == keep) ?? Installations.FirstOrDefault();
        string now = show != null && Shows.Contains(show) ? show : BuiltInShow;
        bool same = SelectedShow == now;
        SelectedShow = now;
        if (same) LoadTimelines(); // the show may have been edited on another screen
    }

    public override void Entered()
    {
        Refresh();
        Calibration.RefreshDevice();
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Tick());
        _timer.Start();
    }

    /// <summary>Leaving the screen pauses the music, ends the calibration and switches off the lights this screen lit.</summary>
    public override async Task LeaveAsync()
    {
        _timer?.Stop();
        if (IsPlaying) PlayPause();
        await Calibration.StopAsync();
        await StopLights();
    }

    [RelayCommand]
    private async Task Open()
    {
        try
        {
            if (_picker != null && await _picker.PickMusicAsync() is { } path) await LoadAsync(path);
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>Gives up the load that is under way. Takes effect between its steps; the analysis itself runs to its end.</summary>
    [RelayCommand]
    private void Cancel() => _loading?.Cancel();

    /// <summary>Analyses the file off the UI thread, or reads the analysis kept from an earlier load of the same
    /// content, and loads it into the player.</summary>
    public async Task LoadAsync(string path)
    {
        _loading?.Cancel();
        var cts = _loading = new CancellationTokenSource();
        var ct = cts.Token;
        void Report(string status, double progress = double.NaN) => _post(() =>
        {
            if (_loading != cts) return; // a newer load took over
            Status = status;
            ProgressUnknown = double.IsNaN(progress);
            if (!ProgressUnknown) Progress = progress;
        });

        IsBusy = true;
        Report("Reading…");
        try
        {
            // The path may come from a show made elsewhere: a share is not opened (Windows would log in there).
            if (ProjectPackage.IsNetworkPath(path))
                throw new InvalidOperationException("music on a network share is not opened. Copy the file to this device and pick it again.");
            var (analysis, play) = await Task.Run(() =>
            {
                string hash = Hash(path), play = path; // the analysis goes by the picked file's content, also for a WAV copy
                ct.ThrowIfCancellationRequested();
                if (DecodedAudio.NeedsDecoding(path))
                {
                    if (_decoder == null)
                        throw new InvalidOperationException($"{Path.GetExtension(path)} files cannot be read on this device. Use an mp3, wav or flac file.");
                    Report("Converting…");
                    Directory.CreateDirectory(_workspace.MusicFolder);
                    play = DecodedAudio.EnsureWav(_decoder, path, Path.Combine(_workspace.MusicFolder, hash + ".wav"), p => Report("Converting…", p), ct);
                }
                string cache = Path.Combine(_workspace.MusicFolder, hash + ".analysis.json");
                ct.ThrowIfCancellationRequested();
                if (File.Exists(cache))
                    try { return (MusicAnalysisStore.Load(cache), play); }
                    catch (InvalidDataException) { /* damaged or from another release: analyse again */ }
                ct.ThrowIfCancellationRequested();
                using var file = File.OpenRead(play);
                var (mono, rate) = _player.DecodeMono(file, p => Report("Decoding…", p), ct);
                Report("Analysing…");
                var a = MusicAnalyzer.Analyze(mono, rate);
                ct.ThrowIfCancellationRequested();
                // Written through AtomicFile (whole or not at all). Another load of the same song may be writing
                // the same content right now, or the folder may be read-only: the analysis is good either way.
                try { MusicAnalysisStore.Save(a, cache); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return (a, play);
            }, ct);
            if (_loading != cts) return;

            if (IsPlaying) PlayPause();
            await Calibration.StopAsync();
            FilePath = path;
            _playPath = play;
            Analysis = analysis;
            BeatCount = 0;
            OnPropertyChanged(nameof(TimeText));
            if (LoadPlayer())
                Status = $"{analysis.Beats.Length} beats" + (analysis.Tempo > 0 ? $", {analysis.Tempo:0} beats per minute." : ", no clear tempo.");
        }
        catch (OperationCanceledException)
        {
            if (_loading == cts) Status = "Cancelled.";
        }
        catch (Exception e)
        {
            if (_loading == cts) Status = $"'{Path.GetFileName(path)}' could not be read: {e.Message}";
        }
        finally
        {
            if (_loading == cts)
            {
                _loading = null;
                IsBusy = false;
            }
        }
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    /// <summary>Puts the song into the player, at its start. False (and a <see cref="Status"/>) if it cannot play.</summary>
    private bool LoadPlayer()
    {
        try
        {
            IsPlaying = false;
            _player.Load(File.OpenRead(_playPath!));
            _lastPosition = Position = 0;
            return true;
        }
        catch (Exception e)
        {
            Status = $"The music cannot be played: {e.Message}";
            return false;
        }
    }

    [RelayCommand]
    private void PlayPause()
    {
        if (FilePath == null || Calibration.IsRunning) return;
        try
        {
            if (IsPlaying) _player.Pause();
            else
            {
                if (_player.PositionSeconds >= _player.DurationSeconds - 0.05) Seek(0); // played to the end: again
                _player.Play();
            }
            IsPlaying = !IsPlaying;
        }
        catch (Exception e) { Status = e.Message; }
    }

    [RelayCommand]
    private void Seek(double seconds)
    {
        if (FilePath == null || Calibration.IsRunning) return;
        try
        {
            _player.Seek(seconds);
            _lastPosition = Position = _player.PositionSeconds; // the beats skipped over do not count
            UpdateMeters();
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>Follows the player: playhead, meters, beats, the end of the song. Runs about 30 times a second while
    /// the screen shows.</summary>
    public void Tick()
    {
        if (FilePath == null || Calibration.IsRunning) return;
        double now;
        bool playing;
        try
        {
            now = _player.PositionSeconds;
            playing = _player.IsPlaying;
        }
        catch (Exception) { return; }

        // BeatsBetween, not MusicFrame.Beat: a beat lasts 10 ms and would fall between two ticks.
        if (Analysis != null) BeatCount += Analysis.BeatsBetween(_lastPosition, now).Count;
        _lastPosition = Position = now;
        UpdateMeters();
        if (IsPlaying && !playing) // played to the end
        {
            IsPlaying = false;
            _ = StopLights();
        }
    }

    private void UpdateMeters()
    {
        if (Analysis == null) return;
        var m = Analysis.At(Position);
        (Bass, Mid, Treble, Level, BeatPulse) = (m.Bass, m.Mid, m.Treble, m.Level, m.BeatPulse);
    }

    /// <summary>Plays the music from where it is, with the chosen show on the chosen installation's lights.</summary>
    [RelayCommand]
    private async Task PlayWithLights()
    {
        if (WithLights) return;
        if (Analysis is not { } analysis || FilePath == null)
        {
            Status = "Open a music file first.";
            return;
        }
        await Calibration.StopAsync();
        WithLights = _connecting = true;
        try
        {
            if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first (create one on the Installations screen).");
            var inst = _workspace.LoadInstallation(choice.Id);
            var (show, timeline) = ShowToPlay(analysis);
            Status = "Connecting…";
            await _output.StartAsync(inst, show, owner: Title);
            if (!WithLights) // stopped or left while connecting
            {
                await _output.StopAsync();
                return;
            }
            Calibration.RefreshDevice(); // the delay of the device the sound comes out of now
            _output.Play(timeline, _player, analysis);
            _settings.LastInstallationId = choice.Id;
            if (!IsPlaying) PlayPause();
            if (!IsPlaying) throw new InvalidOperationException(Status); // the music did not start; PlayPause said why
            Status = _output.StatusText;
        }
        catch (Exception e)
        {
            WithLights = false;
            await _output.StopAsync();
            Status = e.Message;
        }
        finally
        {
            _connecting = false;
        }
    }

    /// <summary>Switches off the lights this screen lit; the music plays on. Does nothing while this screen's lights
    /// are not on, so it never stops what another screen plays.</summary>
    [RelayCommand]
    private async Task StopLights()
    {
        if (!WithLights) return;
        WithLights = false;
        await _output.StopAsync();
        Status = _output.StatusText;
    }

    /// <summary>Starts the latency calibration on the chosen installation (the music pauses, this screen's show
    /// ends), or stops it.</summary>
    [RelayCommand]
    private async Task ToggleCalibration()
    {
        if (Calibration.IsRunning)
        {
            await Calibration.StopAsync();
            return;
        }
        try
        {
            if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first (create one on the Installations screen).");
            var inst = _workspace.LoadInstallation(choice.Id);
            if (IsPlaying) PlayPause();
            WithLights = false; // the calibration takes the engine over; starting it stops what played
            await Calibration.StartAsync(inst);
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>The saved show with its <see cref="SelectedTimeline"/> (its first one if that is not in it), or the built-in show.</summary>
    private (Show, Timeline) ShowToPlay(MusicAnalysis analysis)
    {
        if (SelectedShow is { } name && name != BuiltInShow)
        {
            var show = _workspace.LoadShow(name);
            return show.Timelines.Count > 0
                ? (show, show.Timelines.Find(t => t.Name == SelectedTimeline) ?? show.Timelines[0])
                : throw new InvalidOperationException($"The show '{name}' has no timeline.");
        }
        double length = Math.Max(analysis.Duration, 1);
        var builtIn = new Timeline
        {
            Name = BuiltInShow,
            Length = length,
            Tracks =
            [
                new Track { Clips = [new Clip { Duration = length, Content = new SpectrumByHeight() }] },
                new Track { Blend = BlendMode.Add, Clips = [new Clip { Duration = length, Content = new BeatPulse { Params = { ["floor"] = new ConstantParam(0) } } }] },
            ],
        };
        return (new Show { Timelines = [builtIn] }, builtIn);
    }
}
