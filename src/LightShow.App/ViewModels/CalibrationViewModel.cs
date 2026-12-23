using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.ViewModels;

/// <summary>
/// The delay between what the player counts and what is heard, per audio output device. It keeps
/// <see cref="OutputEngine.LatencySeconds"/> at the value for the device the sound comes out of now, also when that
/// device changes in the middle of a show. To find the value, the calibration plays a high and a low beep in turn,
/// half a second apart, and switches all lights on with the high and off with the low one; the user moves
/// <see cref="OffsetMs"/> until light and sound agree, then saves.
/// </summary>
public sealed partial class CalibrationViewModel : ObservableObject
{
    public const double MaxOffsetMs = 500;
    /// <summary>Seconds from one high beep to the next; the low beep is halfway.</summary>
    public const double Period = 1;

    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly IAudioPlayer _player;
    private readonly OutputEngine _output;
    private bool _connecting;
    private int _starts; // counts starts and abandons: a start that is not the newest any more leaves the engine alone, it is another's now

    /// <param name="post">Runs an action on the UI thread; tests pass a direct call.</param>
    public CalibrationViewModel(Workspace workspace, AppSettings settings, IAudioPlayer player, OutputEngine output, Action<Action>? post = null)
    {
        _workspace = workspace;
        _settings = settings;
        _player = player;
        _output = output;
        post ??= a => Dispatcher.UIThread.Post(a);
        player.DeviceChanged += () => post(RefreshDevice);
        output.StatusChanged += () =>
        {
            if (!IsRunning || _connecting) return;
            Status = output.StatusText;
            if (output.Status == OutputStatus.Stopped) End(); // it stopped by itself
        };
    }

    /// <summary>The device the offset belongs to.</summary>
    [ObservableProperty] public partial string DeviceName { get; private set; } = "";

    /// <summary>Milliseconds the lights are shown later than the player's position (negative: earlier), −500..500.
    /// Applies at once, to the calibration and to a show that plays.</summary>
    [ObservableProperty] public partial double OffsetMs { get; set; }

    /// <summary>Says that the device was never calibrated and whose value is used instead; null when it was.</summary>
    [ObservableProperty] public partial string? Hint { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(StartText))] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    public string StartText => IsRunning ? "Stop calibration" : "Start calibration";

    partial void OnOffsetMsChanged(double value)
    {
        double clamped = double.IsNaN(value) ? 0 : Math.Clamp(value, -MaxOffsetMs, MaxOffsetMs);
        if (clamped != value) OffsetMs = clamped; // comes back here
        else _output.LatencySeconds = value / 1000;
    }

    /// <summary>Reads which device the sound comes out of and switches to its saved offset. A device that was never
    /// calibrated gets the offset calibrated last, and <see cref="Hint"/> says so.</summary>
    public void RefreshDevice()
    {
        DeviceName = _player.OutputDeviceName is { Length: > 0 } name ? name : "Default output";
        if (_settings.AudioLatencyMs.TryGetValue(DeviceName, out double ms))
        {
            OffsetMs = ms;
            Hint = null;
        }
        else if (_settings.LastCalibratedAudioDevice is { } last && _settings.AudioLatencyMs.TryGetValue(last, out ms))
        {
            OffsetMs = ms;
            Hint = $"'{NetText.OneLine(DeviceName, 30, "…")}' is not calibrated: using the {ms:0} ms of '{NetText.OneLine(last, 30, "…")}'.";
        }
        else
        {
            Hint = $"'{NetText.OneLine(DeviceName, 30, "…")}' is not calibrated.";
        }
        _output.LatencySeconds = OffsetMs / 1000; // also when the number did not change
    }

    /// <summary>Saves the offset for the current output device.</summary>
    [RelayCommand]
    private void Save()
    {
        if (DeviceName.Length == 0) RefreshDevice();
        double ms = OffsetMs; // RefreshDevice may have replaced it; then that is what is shown and saved
        _settings.AudioLatencyMs[DeviceName] = ms;
        _settings.LastCalibratedAudioDevice = DeviceName;
        try
        {
            _workspace.SaveSettings(_settings);
            Hint = null;
            Status = _workspace.SettingsAreNewer
                ? $"{ms:0} ms for '{DeviceName}' holds until the app closes: settings.json is from a newer LightShow."
                : $"Saved {ms:0} ms for '{DeviceName}'.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Status = NetText.OneLine($"The settings could not be saved. {e.Message}", 120, "…");
        }
    }

    /// <summary>Starts the beeps and the blinking on this installation's lights. Never throws; trouble ends up in
    /// <see cref="Status"/> with the lights off.</summary>
    public async Task StartAsync(Installation inst)
    {
        if (IsRunning) return;
        IsRunning = _connecting = true;
        int mine = ++_starts;
        try
        {
            RefreshDevice();
            Status = "Connecting…";
            await _output.StartAsync(inst, new Show(), owner: "the latency calibration");
            if (mine != _starts) return; // abandoned (and maybe started again) while connecting: the engine is the other one's now
            if (!IsRunning) // stopped while connecting
            {
                await _output.StopAsync();
                return;
            }
            _player.Load(new MemoryStream(BeepWav()), loop: true);
            Rgb[] on = new Rgb[inst.Leds.Count], off = new Rgb[inst.Leds.Count];
            Array.Fill(on, Rgb.White);
            _output.PlayFrames(_ => LightsOn(_player.PositionSeconds - _output.LatencySeconds) ? on : off);
            _player.Play();
            Status = "High beep: lights on. Low beep: lights off. Move the slider until they agree, then save."
                     + (_player.Volume <= 0 ? " The music volume is at 0 %: turn it up to hear the beeps." : "");
        }
        catch (Exception e)
        {
            if (mine != _starts) return;
            IsRunning = false;
            await _output.StopAsync();
            Status = NetText.OneLine(e.Message, 120, "…");
        }
        finally
        {
            if (mine == _starts) _connecting = false;
        }
    }

    /// <summary>Stops the beeps and switches the lights off. Does nothing (and stops nobody else's output) while the
    /// calibration is not running. Never throws.</summary>
    public async Task StopAsync()
    {
        if (!IsRunning) return;
        End();
        await _output.StopAsync();
        Status = _output.StatusText;
    }

    /// <summary>Ends the calibration without touching the output: something else is about to play on the lights
    /// and takes the engine over. The beeps stop. Only for one that starts the same engine: nobody else switches
    /// the lights off.</summary>
    public void Abandon()
    {
        if (!IsRunning) return;
        _starts++;
        _connecting = false;
        End();
    }

    private void End()
    {
        try { _player.Pause(); }
        catch (Exception) { /* the sound is gone anyway */ }
        IsRunning = false;
    }

    /// <summary>Whether the lights are on at <paramref name="t"/> seconds of the beeps (any number, also negative):
    /// on from the high beep to the low one.</summary>
    public static bool LightsOn(double t) => (t % Period + Period) % Period < Period / 2;

    /// <summary>One period as a WAV file (mono, 16 bit): a high beep at the start, a low one halfway.</summary>
    public static byte[] BeepWav()
    {
        const int rate = 44100, samples = (int)(rate * Period), beep = rate * 80 / 1000, fade = rate * 5 / 1000;
        var wav = new MemoryStream();
        using (var w = new BinaryWriter(wav))
        {
            w.Write("RIFF"u8); w.Write(36 + samples * 2); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(samples * 2);
            for (int i = 0; i < samples; i++)
            {
                int n = i % (samples / 2); // sample within its beep's half
                double gain = n >= beep ? 0 : Math.Min(1, Math.Min(n, beep - n) / (double)fade); // short fades: no clicks
                double hz = i < samples / 2 ? 1760 : 440;
                w.Write((short)(gain * 0.6 * short.MaxValue * Math.Sin(2 * Math.PI * hz * n / rate)));
            }
        }
        return wav.ToArray();
    }
}
