namespace LightShow.App.Platform;

/// <summary>Plays one piece of audio and says where it is; also the clock a timeline follows.</summary>
public interface IAudioPlayer : IPlaybackClock, IDisposable
{
    /// <summary>Replaces what was loaded; paused at the start. The player owns the stream from here on.</summary>
    /// <param name="loop">Start again at the end, without a gap.</param>
    void Load(Stream audio, bool loop = false);

    void Play();
    void Pause();
    void Seek(double seconds);

    /// <summary>False when paused, never started or played to the end.</summary>
    bool IsPlaying { get; }
    double DurationSeconds { get; }

    /// <summary>How loud everything this player plays comes out, 0 (silent) to 1 (as recorded, the default). Kept
    /// over loads. Never changes what <see cref="DecodeMono"/> returns.</summary>
    double Volume { get; set; }

    /// <summary>The device the sound comes out of; null if that is not known.</summary>
    string? OutputDeviceName { get; }
    /// <summary>The sound now comes out of another device (e.g. Bluetooth connected). May be raised on any thread.</summary>
    event Action? DeviceChanged;

    /// <summary>The whole file as one channel (the mean of its channels), for analysis. Does not touch what plays.</summary>
    /// <param name="progress">Gets 0..1 where the length is known beforehand.</param>
    (float[] Mono, int SampleRate) DecodeMono(Stream audio, Action<double>? progress = null, CancellationToken ct = default);
}

/// <summary>Lets the user choose a file.</summary>
public interface IFilePicker
{
    /// <summary>The path of the music file chosen, null if none was.</summary>
    Task<string?> PickMusicAsync();

    /// <summary>The chosen <c>.lightshow</c> package, to read; null if none was chosen. The caller closes it.</summary>
    Task<Stream?> OpenPackageAsync();

    /// <summary>The place the user chose for a new <c>.lightshow</c> package, to write; null if none was. The caller closes it.</summary>
    Task<Stream?> SavePackageAsync(string suggestedName);
}
