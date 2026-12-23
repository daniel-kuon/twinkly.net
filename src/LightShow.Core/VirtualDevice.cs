namespace LightShow.Core;

/// <summary>In-memory device that records what it is sent. For tests and previews.</summary>
public sealed class VirtualDevice(string id, int pixelCount, ColorFormat format = ColorFormat.Rgb) : ILightDevice, IMovieStorage, ISolidColorOutput
{
    public string Id { get; } = id;
    /// <summary>The id, unless a test gives it a name of its own.</summary>
    public string Name { get; init; } = id;
    public int PixelCount => pixelCount;
    public ColorFormat ColorFormat => format;
    public DeviceCapabilities Capabilities { get; } = new(Realtime: true, MovieUpload: true, MovieCapacityFrames: int.MaxValue, MaxFps: 60);

    public List<Rgb[]> SentFrames { get; } = [];
    /// <summary>True after <see cref="SetOffAsync"/> until something is shown again.</summary>
    public bool IsOff { get; private set; }
    public IReadOnlyList<Rgb[]>? UploadedMovie { get; private set; }

    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default)
    {
        var copy = frame.ToArray();
        lock (SentFrames)
            SentFrames.Add(copy);
        IsOff = false;
        return Task.CompletedTask;
    }

    /// <summary>Colors received over the solid-color path (not added to <see cref="SentFrames"/>).</summary>
    public List<Rgb> SolidColors { get; } = [];

    public Task SetSolidColorAsync(Rgb color, CancellationToken ct = default)
    {
        lock (SolidColors)
            SolidColors.Add(color);
        IsOff = false;
        return Task.CompletedTask;
    }

    public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default)
    {
        UploadedMovie = frames;
        AddMovie("LightShow", frames, Math.Max(1, (int)Math.Round(fps)));
        return Task.CompletedTask;
    }

    /// <summary>A movie stored on the virtual device. <paramref name="Downloadable"/> false imitates firmware that cannot export it.</summary>
    public sealed record StoredMovie(string Id, string Name, int Fps, IReadOnlyList<Rgb[]> Frames, bool Downloadable = true);

    /// <summary>The movies on the device; change freely to imitate renames, edits and deletions.</summary>
    public List<StoredMovie> Movies { get; } = [];
    private int _nextMovieId = 1;

    /// <summary>Stores a named movie, as if a user had put it on the device. Ids are never reused.</summary>
    public StoredMovie AddMovie(string name, IReadOnlyList<Rgb[]> frames, int fps, bool downloadable = true)
    {
        var movie = new StoredMovie((_nextMovieId++).ToString(System.Globalization.CultureInfo.InvariantCulture), name, fps, frames, downloadable);
        Movies.Add(movie);
        return movie;
    }

    private DeviceMovieInfo InfoOf(StoredMovie m) => new(m.Id, m.Name, m.Fps, pixelCount, m.Frames.Count, $"{format.ToString().ToLowerInvariant()}_raw");

    public Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeviceMovieInfo>>([.. Movies.Select(InfoOf)]);

    public Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default)
    {
        var movie = Movies.Find(m => m.Id == movieId) ?? throw new KeyNotFoundException($"Device '{Id}' has no movie '{movieId}'.");
        if (!movie.Downloadable)
            return Task.FromResult<DownloadedMovie?>(null);

        int frameSize = pixelCount * ColorEncoder.BytesPerLed(format);
        var raw = new byte[movie.Frames.Count * frameSize];
        for (int i = 0; i < movie.Frames.Count; i++)
            ColorEncoder.Encode(movie.Frames[i], format, raw.AsSpan(i * frameSize, frameSize));
        return Task.FromResult<DownloadedMovie?>(new DownloadedMovie(InfoOf(movie), raw));
    }

    public Task PlayMovieAsync(CancellationToken ct = default)
    {
        IsOff = false;
        return Task.CompletedTask;
    }

    public Task SetOffAsync(CancellationToken ct = default)
    {
        IsOff = true;
        return Task.CompletedTask;
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
