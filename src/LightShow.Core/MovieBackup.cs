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
/// and <c>&lt;root&gt;/index.json</c> (which device had which movie under which name).
/// <para>Twinkly firmware cannot export stored movies, so <see cref="BackupAsync"/> finds nothing to save there. The app
/// must call <see cref="RecordUploadAsync"/> with every movie before uploading it: that is the only copy the PC will ever get.</para>
/// <para>One instance is not thread-safe, but several instances (also in several processes) may work on the same folder:
/// each operation holds <c>&lt;root&gt;/.lock</c> and reads the index again before changing it.</para>
/// </summary>
/// <param name="backupRoot">The backup folder; created when first written to.</param>
/// <param name="lockTimeout">How long an operation waits for another instance to let go of the folder; 30 seconds if null
/// (an upload may have to wait for a running backup).</param>
/// <exception cref="InvalidDataException">The folder's <c>index.json</c> is damaged or was saved by a newer release.</exception>
public sealed class MovieBackup(string backupRoot, TimeSpan? lockTimeout = null)
{
    private readonly TimeSpan _lockTimeout = lockTimeout ?? TimeSpan.FromSeconds(30);

    /// <summary>The newest index.json / metadata format this release reads and the one it writes.</summary>
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private sealed record IndexFile(int Version, List<BackupEntry> Entries);

    private readonly string _movies = Path.Combine(backupRoot, "movies");
    private readonly string _indexPath = Path.Combine(backupRoot, "index.json");
    private readonly string _lockPath = Path.Combine(backupRoot, ".lock");
    private readonly List<BackupEntry> _index = LoadIndex(Path.Combine(backupRoot, "index.json"));

    /// <summary>Every (device, movie) seen so far, including movies that are no longer on the device. As of this
    /// instance's last operation (or its creation); other instances' later changes are not in it.</summary>
    public IReadOnlyList<BackupEntry> Index => _index;

    /// <summary>What makes two movies "the same version": lowercase hex SHA-256 over the UTF-8 line
    /// <c>[fps,leds per frame,frame count,"byte format",byte count]\n</c> (a JSON array as System.Text.Json writes it)
    /// followed by the raw frames. JSON escapes whatever the byte format contains and the byte count frames the two parts,
    /// so no byte can pass for another field's. Name and id are not part of it, so a rename is not a new version.</summary>
    public static string Hash(DownloadedMovie m)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(JsonSerializer.SerializeToUtf8Bytes<object[]>(
            [m.Info.Fps, m.Info.LedsPerFrame, m.Info.FrameCount, m.Info.ByteFormat, m.RawFrames.Length]));
        sha.AppendData("\n"u8);
        sha.AppendData(m.RawFrames);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>Backs up every movie <paramref name="storage"/> lists. A movie that fails becomes a line in
    /// <see cref="BackupReport.Errors"/>; the others are still backed up.</summary>
    /// <remarks>Every movie is downloaded on every run: only its content tells whether it is already saved.</remarks>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled. What was saved until then stays saved.</exception>
    /// <exception cref="IOException">Another backup kept the folder locked for too long.</exception>
    /// <exception cref="InvalidDataException">The index was damaged since this instance was created.</exception>
    public async Task<BackupReport> BackupAsync(ILightDevice device, IMovieStorage storage, CancellationToken ct = default)
    {
        using var folderLock = await LockAndReloadAsync(ct);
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
                    Record(device.Id, device.Name, info, hash, onDevice);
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
            // Must not throw: that would replace a cancellation, or lose the report of what was saved.
            if (indexChanged)
                try { SaveIndex(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"Could not save the backup index '{_indexPath}': {e.Message}");
                }
        }

        return new BackupReport(saved, alreadyPresent, notDownloadable, errors);
    }

    /// <summary>Saves a movie the app is about to upload to <paramref name="device"/>. Call it BEFORE the upload: Twinkly
    /// firmware cannot export a stored movie, so afterwards there is nothing to back up from. Content that is already in
    /// the backup is not written again; a device that is already listed with this content keeps its entry, which gets
    /// the movie's current name (the old one moves to <see cref="BackupEntry.PreviousNames"/>) and a new <see cref="BackupEntry.LastSeen"/>.</summary>
    /// <param name="movie">The frames as they are sent to the device. An empty <see cref="DeviceMovieInfo.MovieId"/>
    /// (the device has not given one yet) keeps the id already recorded for this content, or else is recorded as <c>"upload:" + hash</c>; the next <see cref="BackupAsync"/>
    /// that finds the movie on the device replaces it with the real id.</param>
    /// <returns>The movie's <see cref="Hash"/>.</returns>
    /// <exception cref="IOException">The movie could not be saved, or another backup kept the folder locked for too long.</exception>
    /// <exception cref="InvalidDataException">The index was damaged since this instance was created.</exception>
    public async Task<string> RecordUploadAsync(DeviceInfo device, DownloadedMovie movie, CancellationToken ct = default)
    {
        using var folderLock = await LockAndReloadAsync(ct);
        string hash = Hash(movie);
        Store(movie, hash);
        string id = movie.Info.MovieId;
        if (string.IsNullOrEmpty(id))
            id = _index.Find(e => e.DeviceId == device.Id && e.Hash == hash)?.MovieId ?? "upload:" + hash;
        Record(device.Id, device.Name, movie.Info with { MovieId = id }, hash, []);
        SaveIndex();
        return hash;
    }

    private void SaveIndex() =>
        AtomicFile.WriteAllText(_indexPath, JsonSerializer.Serialize(new IndexFile(CurrentVersion, _index), Options));

    /// <summary>Takes the folder for this instance alone and reads the index as other instances left it.
    /// Dispose the result to let the others in.</summary>
    private async Task<IDisposable> LockAndReloadAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(backupRoot);
        var giveUp = DateTime.UtcNow + _lockTimeout;
        FileStream folderLock;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                folderLock = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException e) when (DateTime.UtcNow >= giveUp)
            {
                throw new IOException($"The movie backup folder '{backupRoot}' is in use by another backup ('{_lockPath}' stayed locked for {_lockTimeout.TotalSeconds:0.#} seconds). Try again when it has finished.", e);
            }
            catch (IOException) { }
            await Task.Delay(50, ct);
        }

        try
        {
            var index = LoadIndex(_indexPath);
            _index.Clear();
            _index.AddRange(index);
        }
        catch
        {
            folderLock.Dispose();
            throw;
        }
        return folderLock;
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

    private void Record(string deviceId, string deviceName, DeviceMovieInfo info, string hash, HashSet<string> onDevice)
    {
        var now = DateTimeOffset.UtcNow;
        // The same movie as last time, or the same content whose old id is gone from the device (stored again under
        // another id). Same content under two ids that both exist are two movies and get an entry each.
        int i = _index.FindIndex(e => e.DeviceId == deviceId && e.Hash == hash && e.MovieId == info.MovieId);
        if (i < 0)
            i = _index.FindIndex(e => e.DeviceId == deviceId && e.Hash == hash && !onDevice.Contains(e.MovieId));

        if (i < 0)
        {
            _index.Add(new BackupEntry(hash, deviceId, deviceName, info.Name, info.MovieId, now, now));
            return;
        }

        var old = _index[i];
        _index[i] = old with
        {
            DeviceName = deviceName,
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
