using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Effects;

namespace LightShow.App.ViewModels;

/// <summary>The music of the Show screen: loads a file and analyses it (once per file: the result is kept in the
/// workspace's music folder under the file's hash), holds the player's volume and the live meters at the playhead, and
/// hosts the latency <see cref="Calibration"/>. The timeline decides what plays. No error leaves this class; they end
/// up in <see cref="Status"/>.</summary>
public sealed partial class MusicViewModel : ObservableObject
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly IAudioPlayer _player;
    private readonly Action<Action> _post;
    private readonly IAudioDecoder? _decoder;
    private string? _playPath; // what the player reads for FilePath: the file itself, or the WAV copy made of it
    private CancellationTokenSource? _loading;
    private double _lastPosition;

    /// <param name="output">Not used any more (the timeline plays the lights); kept so that callers stay as they are.</param>
    /// <param name="picker">Not used any more (the timeline picks its music).</param>
    /// <param name="post">Runs an action on the UI thread; tests pass a direct call.</param>
    /// <param name="decoder">Reads what the player cannot (m4a, aac, mp4); without it such files are refused.</param>
    public MusicViewModel(Workspace workspace, AppSettings settings, IAudioPlayer player, OutputEngine output,
        CalibrationViewModel calibration, IFilePicker? picker = null, Action<Action>? post = null, IAudioDecoder? decoder = null)
    {
        _decoder = decoder;
        _workspace = workspace;
        _settings = settings;
        _player = player;
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        Calibration = calibration;
        player.Volume = Volume / 100;
        calibration.PropertyChanged += (_, e) =>
        {
            // The beeps took the player: give it the song back.
            if (e.PropertyName == nameof(CalibrationViewModel.IsRunning) && !calibration.IsRunning && FilePath != null) LoadPlayer();
        };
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
                    play = DecodedAudio.EnsureWav(_decoder, path, hash, DecodedAudio.CacheFolder(_workspace), p => Report("Converting…", p), ct);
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

    /// <summary>Takes the player's place as it is, after something else moved it (the timeline's playhead): the
    /// beats skipped over do not count.</summary>
    public void Resync()
    {
        if (FilePath == null || Calibration.IsRunning) return;
        try
        {
            _lastPosition = Position = _player.PositionSeconds;
            UpdateMeters();
        }
        catch (Exception) { /* the next Tick tries again */ }
    }

    /// <summary>Follows the player: playhead, meters, beats, the end of the song. The timeline calls it about 30 times
    /// a second while the Show screen shows.</summary>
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
        if (IsPlaying && !playing) IsPlaying = false; // played to the end
    }

    private void UpdateMeters()
    {
        if (Analysis == null) return;
        var m = Analysis.At(Position);
        (Bass, Mid, Treble, Level, BeatPulse) = (m.Bass, m.Mid, m.Treble, m.Level, m.BeatPulse);
    }

    /// <summary>Starts the latency calibration on the installation with this id (the music pauses), or stops it.
    /// The Show screen stops what it plays first.</summary>
    [RelayCommand]
    private async Task ToggleCalibration(string? installationId)
    {
        if (Calibration.IsRunning)
        {
            await Calibration.StopAsync();
            return;
        }
        try
        {
            if (installationId == null) throw new InvalidOperationException("Pick an installation first (create one on the Installations screen).");
            var inst = _workspace.LoadInstallation(installationId);
            if (IsPlaying) PlayPause();
            await Calibration.StartAsync(inst);
        }
        catch (Exception e) { Status = e.Message; }
    }
}
