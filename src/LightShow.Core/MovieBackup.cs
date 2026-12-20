using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LightShow.Core;

/// <summary>One movie seen on one device. <paramref name="Hash"/> names the stored content (<c>movies/&lt;hash&gt;.bin</c>).</summary>
public sealed record BackupEntry(string Hash, string DeviceId, string DeviceName, string MovieName, string MovieId, DateTimeOffset FirstSeen, DateTimeOffset LastSeen)
{
    /// <summary>Names this same content had on this device before, oldest first.</summary>
    public IReadOnlyList<string> PreviousNames { get; init; } = [];
}

/// <param name="Saved">Movies written to the backup, including damaged copies that were replaced.</param>
/// <param name="AlreadyPresent">Movies whose exact content was already in the backup; nothing was written for them.</param>
/// <param name="NotDownloadable">Movies the device lists but its firmware cannot export.</param>
/// <param name="Errors">One readable line per movie (or device) that failed.</param>
public sealed record BackupReport(int Saved, int AlreadyPresent, int NotDownloadable, IReadOnlyList<string> Errors);

/// <summary>
/// Copies the movies stored on devices to a folder on the PC. Content-addressed and shared by all devices:
/// <c>&lt;root&gt;/movies/&lt;hash&gt;.bin</c> (raw frames as the device gave them), <c>&lt;hash&gt;.json</c> (how to play them)
/// and <c>&lt;root&gt;/index.json</c> (which device had which movie under which name). Not thread-safe; one
/// instance per backup folder.
/// </summary>
/// <exception cref="InvalidDataException">The folder's <c>index.json</c> is damaged or was saved by a newer release.</exception>
public sealed class MovieBackup(string backupRoot)
{
    /// <summary>The newest index.json / metadata format this release reads and the one it writes.</summary>
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private sealed record IndexFile(int Version, List<BackupEntry> Entries);

    private readonly string _movies = Path.Combine(backupRoot, "movies");
    private readonly string _indexPath = Path.Combine(backupRoot, "index.json");
    private readonly List<BackupEntry> _index = LoadIndex(Path.Combine(backupRoot, "index.json"));

    /// <summary>Every (device, movie) seen so far, including movies that are no longer on the device.</summary>
    public IReadOnlyList<BackupEntry> Index => _index;

    /// <summary>What makes two movies "the same version": lowercase hex SHA-256 over the raw frames followed by
    /// <c>"fps|leds per frame|frame count|byte format"</c>. Name and id are not part of it, so a rename is not a new version.</summary>
    public static string Hash(DownloadedMovie m)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(m.RawFrames);
        sha.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{m.Info.Fps}|{m.Info.LedsPerFrame}|{m.Info.FrameCount}|{m.Info.ByteFormat}")));
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>Backs up every movie <paramref name="storage"/> lists. A movie that fails becomes a line in
    /// <see cref="BackupReport.Errors"/>; the others are still backed up.</summary>
    /// <remarks>Every movie is downloaded on every run: only its content tells whether it is already saved.</remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled. What was saved until then stays saved.</exception>
    public async Task<BackupReport> BackupAsync(ILightDevice device, IMovieStorage storage, CancellationToken ct = default)
    {
        int saved = 0, alreadyPresent = 0, notDownloadable = 0;
        var errors = new List<string>();

        // Not "is not OperationCanceledException": an HTTP timeout is one too and is an error, not a cancellation.
        IReadOnlyList<DeviceMovieInfo> movies;
        try { movies = await storage.ListMoviesAsync(ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return new BackupReport(0, 0, 0, [$"Device '{device.Name}': could not list the movies: {e.Message}"]);
        }

        var onDevice = movies.Select(m => m.MovieId).ToHashSet();
        bool indexChanged = false;
        try
        {
            foreach (var info in movies)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var movie = await storage.DownloadMovieAsync(info.MovieId, ct);
                    if (movie is null)
                    {
                        notDownloadable++;
                        continue;
                    }

                    string hash = Hash(movie);
                    if (Store(movie, hash)) saved++;
                    else alreadyPresent++;
                    Record(device, info, hash, onDevice);
                    indexChanged = true;
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    errors.Add($"Device '{device.Name}', movie '{info.Name}': {e.Message}");
                }
            }
        }
        finally
        {
            if (indexChanged)
                AtomicFile.WriteAllText(_indexPath, JsonSerializer.Serialize(new IndexFile(CurrentVersion, _index), Options));
        }

        return new BackupReport(saved, alreadyPresent, notDownloadable, errors);
    }

    /// <summary>Writes the movie unless an intact copy is there. A stored copy that no longer hashes to its name is replaced.</summary>
    /// <returns>True if the frames were written.</returns>
    private bool Store(DownloadedMovie movie, string hash)
    {
        Directory.CreateDirectory(_movies);
        string bin = Path.Combine(_movies, hash + ".bin");
        string json = Path.Combine(_movies, hash + ".json");
        bool StoredIsIntact() => Hash(movie with { RawFrames = File.ReadAllBytes(bin) }) == hash;

        bool write = !File.Exists(bin) || !StoredIsIntact();
        if (write)
        {
            AtomicFile.WriteAllBytes(bin, movie.RawFrames);
            if (!StoredIsIntact())
                throw new IOException($"'{bin}' reads back differently from what was written.");
        }

        if (write || !File.Exists(json))
            AtomicFile.WriteAllText(json, JsonSerializer.Serialize(new
            {
                Version = CurrentVersion,
                Hash = hash,
                movie.Info.Fps,
                movie.Info.LedsPerFrame,
                movie.Info.FrameCount,
                movie.Info.ByteFormat,
            }, Options));
        return write;
    }

    private void Record(ILightDevice device, DeviceMovieInfo info, string hash, HashSet<string> onDevice)
    {
        var now = DateTimeOffset.UtcNow;
        // The same movie as last time, or the same content whose old id is gone from the device (stored again under
        // another id). Same content under two ids that both exist are two movies and get an entry each.
        int i = _index.FindIndex(e => e.DeviceId == device.Id && e.Hash == hash && e.MovieId == info.MovieId);
        if (i < 0)
            i = _index.FindIndex(e => e.DeviceId == device.Id && e.Hash == hash && !onDevice.Contains(e.MovieId));

        if (i < 0)
        {
            _index.Add(new BackupEntry(hash, device.Id, device.Name, info.Name, info.MovieId, now, now));
            return;
        }

        var old = _index[i];
        _index[i] = old with
        {
            DeviceName = device.Name,
            MovieName = info.Name,
            MovieId = info.MovieId,
            LastSeen = now,
            PreviousNames = old.MovieName == info.Name ? old.PreviousNames : [.. old.PreviousNames.Where(n => n != info.Name), old.MovieName],
        };
    }

    private static List<BackupEntry> LoadIndex(string path)
    {
        if (!File.Exists(path))
            return [];

        IndexFile? file;
        try { file = JsonSerializer.Deserialize<IndexFile>(File.ReadAllText(path), Options); }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new InvalidDataException($"'{path}' is not a movie backup index: {e.Message}", e);
        }

        if (file?.Entries is null) throw new InvalidDataException($"'{path}' does not contain a movie backup index.");
        if (file.Version > CurrentVersion)
            throw new InvalidDataException(
                $"'{path}' is movie backup index version {file.Version}; this program reads up to version {CurrentVersion}. Update the program to open it.");
        return file.Entries;
    }
}
