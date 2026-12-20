using LightShow.Core;

namespace LightShow.Core.Tests;

public class MovieBackupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DeviceMovieInfo Info = new("1", "Snow", 15, 2, 2, "rgb_raw");
    private static readonly byte[] Frames = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    private static Rgb[][] Movie(float level, int frames = 3) =>
        Enumerable.Range(0, frames).Select(i => new[] { new Rgb(level, 0f, 0f), new Rgb(0f, i / 10f, level) }).ToArray();

    /// <summary>Device "tree" with the movies "Snow" and "Fire" stored on it.</summary>
    private static VirtualDevice TwoMovies()
    {
        var device = new VirtualDevice("tree", 2);
        device.AddMovie("Snow", Movie(0.2f), 15);
        device.AddMovie("Fire", Movie(0.9f), 10);
        return device;
    }

    private static async Task WithRoot(Func<string, Task> test)
    {
        string root = Path.Combine(Path.GetTempPath(), $"lightshow-backup-{Guid.NewGuid():N}");
        try { await test(root); }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static string[] BinFiles(string root) => Directory.GetFiles(Path.Combine(root, "movies"), "*.bin");

    /// <summary>Lists what the inner storage lists; downloading the movie named <paramref name="failName"/> throws.</summary>
    private sealed class FailingStorage(IMovieStorage inner, string failName) : IMovieStorage
    {
        public Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default) => inner.ListMoviesAsync(ct);

        public async Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default)
        {
            var movie = await inner.DownloadMovieAsync(movieId, ct);
            return movie?.Info.Name == failName ? throw new IOException("connection lost") : movie;
        }
    }

    [Fact]
    public void Hash_SameContentDifferentName_Equal()
    {
        string hash = MovieBackup.Hash(new DownloadedMovie(Info, Frames));

        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.Equal(hash, MovieBackup.Hash(new DownloadedMovie(Info with { Name = "Renamed", MovieId = "7" }, (byte[])Frames.Clone())));
    }

    [Fact]
    public void Hash_OneByteChanged_Differs()
    {
        string hash = MovieBackup.Hash(new DownloadedMovie(Info, Frames));
        var changed = (byte[])Frames.Clone();
        changed[5] ^= 1;

        Assert.NotEqual(hash, MovieBackup.Hash(new DownloadedMovie(Info, changed)));
        // Same bytes played differently are a different movie too.
        Assert.NotEqual(hash, MovieBackup.Hash(new DownloadedMovie(Info with { Fps = 16 }, Frames)));
        Assert.NotEqual(hash, MovieBackup.Hash(new DownloadedMovie(Info with { LedsPerFrame = 4, FrameCount = 1 }, Frames)));
        Assert.NotEqual(hash, MovieBackup.Hash(new DownloadedMovie(Info with { ByteFormat = "aww_raw" }, Frames)));
    }

    [Fact]
    public void Hash_ByteMovedBetweenFramesAndMetadata_Differs()
    {
        // Unframed, "frames then text" would read both as 01 02 '1' '5' '|' ...: the '1' is a frame byte in one and fps text in the other.
        var a = new DownloadedMovie(Info with { Fps = 15 }, [1, 2]);
        var b = new DownloadedMovie(Info with { Fps = 5 }, [1, 2, (byte)'1']);

        Assert.NotEqual(MovieBackup.Hash(a), MovieBackup.Hash(b));
    }

    [Fact]
    public void Hash_ByteFormatWithSeparators_CannotPassForOtherFields()
    {
        // With a plain "fps|leds|frames|format|length\n" header both of these read "15|2|2|x|4\n|1\n\t".
        var a = new DownloadedMovie(Info with { ByteFormat = "x" }, [(byte)'|', (byte)'1', (byte)'\n', 9]);
        var b = new DownloadedMovie(Info with { ByteFormat = "x|4\n" }, [9]);
        Assert.NotEqual(MovieBackup.Hash(a), MovieBackup.Hash(b));

        // A format that tries to close the array early does not get out of its string either.
        var c = new DownloadedMovie(Info with { ByteFormat = "x\",4]\n" }, [9]);
        Assert.NotEqual(MovieBackup.Hash(a), MovieBackup.Hash(c));
        Assert.NotEqual(MovieBackup.Hash(b), MovieBackup.Hash(c));
    }

    [Fact]
    public async Task LockHeldByAnother_TimesOutWithClearMessage()
    {
        await WithRoot(async root =>
        {
            Directory.CreateDirectory(root);
            await using var device = TwoMovies();
            var info = new DeviceInfo("tree", "virtual", "", "Tree", 2, ColorFormat.Rgb);
            var backup = new MovieBackup(root, TimeSpan.FromMilliseconds(200));

            using (new FileStream(Path.Combine(root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var e = await Assert.ThrowsAsync<IOException>(() => backup.BackupAsync(device, device, Ct));
                Assert.Contains("in use by another backup", e.Message);
                Assert.Contains(root, e.Message);
                await Assert.ThrowsAsync<IOException>(() => backup.RecordUploadAsync(info, new DownloadedMovie(Info, Frames), Ct));
                Assert.False(Directory.Exists(Path.Combine(root, "movies"))); // nothing was written without the lock
            }

            Assert.Equal(2, (await backup.BackupAsync(device, device, Ct)).Saved); // free again
        });
    }

    [Fact]
    public void Hash_IsSha256OfMetadataLineThenFrames()
    {
        byte[] framed = [.. "[15,2,2,\"rgb_raw\",12]\n"u8, .. Frames];

        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(framed)), MovieBackup.Hash(new DownloadedMovie(Info, Frames)));
    }

    [Fact]
    public Task RecordUpload_ThenBackupOfSameMovie_AlreadyPresent() => WithRoot(async root =>
    {
        await using var device = new VirtualDevice("tree", 2);
        device.AddMovie("Snow", Movie(0.2f), 15);
        var onDevice = (await device.DownloadMovieAsync("1", Ct))!;
        var info = new DeviceInfo("tree", "virtual", "", "Tree", 2, ColorFormat.Rgb);
        var backup = new MovieBackup(root);

        // Before the upload the device has not given the movie an id yet.
        string hash = await backup.RecordUploadAsync(info, onDevice with { Info = onDevice.Info with { MovieId = "" } }, Ct);

        Assert.Equal(MovieBackup.Hash(onDevice), hash);
        string bin = Assert.Single(BinFiles(root));
        Assert.Equal(onDevice.RawFrames, File.ReadAllBytes(bin));
        var uploaded = Assert.Single(new MovieBackup(root).Index);
        Assert.Equal((hash, "tree", "Tree", "Snow", "upload:" + hash), (uploaded.Hash, uploaded.DeviceId, uploaded.DeviceName, uploaded.MovieName, uploaded.MovieId));

        // The same content again under another name: nothing stored, the entry gets the new name.
        File.SetLastWriteTimeUtc(bin, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(hash, await backup.RecordUploadAsync(info, onDevice with { Info = onDevice.Info with { MovieId = "", Name = "Blizzard" } }, Ct));
        Assert.Equal(2020, File.GetLastWriteTimeUtc(bin).Year);
        var renamed = Assert.Single(new MovieBackup(root).Index);
        Assert.Equal(("Blizzard", "upload:" + hash, uploaded.FirstSeen), (renamed.MovieName, renamed.MovieId, renamed.FirstSeen));
        Assert.Equal(["Snow"], renamed.PreviousNames);
        Assert.True(renamed.LastSeen >= uploaded.LastSeen);

        var report = await backup.BackupAsync(device, device, Ct);

        Assert.Equal(new BackupReport(0, 1, 0, []), report with { Errors = [] });
        Assert.Empty(report.Errors);
        Assert.Equal(2020, File.GetLastWriteTimeUtc(bin).Year);
        // The sighting on the device takes over the upload's entry and gives it the real id.
        var seen = Assert.Single(backup.Index);
        Assert.Equal((hash, "1", "Snow", uploaded.FirstSeen), (seen.Hash, seen.MovieId, seen.MovieName, seen.FirstSeen));

        // An upload without an id does not take the real id away again.
        await backup.RecordUploadAsync(info, onDevice with { Info = onDevice.Info with { MovieId = "" } }, Ct);
        Assert.Equal("1", Assert.Single(backup.Index).MovieId);
    });

    /// <summary>Downloads take a while, so two backups started together overlap.</summary>
    private sealed class SlowStorage(IMovieStorage inner) : IMovieStorage
    {
        public Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default) => inner.ListMoviesAsync(ct);

        public async Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default)
        {
            await Task.Delay(100, ct);
            return await inner.DownloadMovieAsync(movieId, ct);
        }
    }

    [Fact]
    public Task Backup_TwoInstancesOnSameRootAtOnce_BothInIndex() => WithRoot(async root =>
    {
        await using var tree = TwoMovies();
        await using var window = new VirtualDevice("window", 2);
        window.AddMovie("Rain", Movie(0.4f), 12);
        // Both loaded the (empty) index before either one runs: without the re-load under the lock the later save would drop the earlier one's entries.
        var first = new MovieBackup(root);
        var second = new MovieBackup(root);

        var reports = await Task.WhenAll(
            Task.Run(() => first.BackupAsync(tree, new SlowStorage(tree), Ct), Ct),
            Task.Run(() => second.BackupAsync(window, new SlowStorage(window), Ct), Ct));

        Assert.All(reports, r => Assert.Empty(r.Errors));
        Assert.Equal([2, 1], reports.Select(r => r.Saved));
        Assert.Equal(["Fire", "Rain", "Snow"], new MovieBackup(root).Index.Select(e => e.MovieName).Order());
        Assert.Equal(3, BinFiles(root).Length);
    });

    [Fact]
    public Task Backup_IndexCannotBeSaved_ReportedInErrors() => WithRoot(async root =>
    {
        await using var device = TwoMovies();
        Directory.CreateDirectory(Path.Combine(root, "index.json")); // a folder is in the index's place: saving it fails

        var report = await new MovieBackup(root).BackupAsync(device, device, Ct);

        Assert.Equal(2, report.Saved); // the report survives
        Assert.Contains("index", Assert.Single(report.Errors));
        Assert.Equal(2, BinFiles(root).Length);
    });

    [Fact]
    public Task Backup_CancelledAndIndexCannotBeSaved_ThrowsCancellation() => WithRoot(async root =>
    {
        await using var device = TwoMovies();
        Directory.CreateDirectory(Path.Combine(root, "index.json"));
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MovieBackup(root).BackupAsync(device, new CancellingStorage(device, cts), cts.Token));
        Assert.Single(BinFiles(root)); // the first movie was stored, so the index save was attempted
    });

    /// <summary>Cancels after the first download.</summary>
    private sealed class CancellingStorage(IMovieStorage inner, CancellationTokenSource cts) : IMovieStorage
    {
        public Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default) => inner.ListMoviesAsync(ct);

        public async Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default)
        {
            var movie = await inner.DownloadMovieAsync(movieId, ct);
            cts.Cancel();
            return movie;
        }
    }

    [Fact]
    public Task Backup_SecondRun_AlreadyPresent() => WithRoot(async root =>
    {
        await using var device = TwoMovies();

        var first = await new MovieBackup(root).BackupAsync(device, device, Ct);
        Assert.Equal(new { Saved = 2, AlreadyPresent = 0, NotDownloadable = 0 }, new { first.Saved, first.AlreadyPresent, first.NotDownloadable });
        Assert.Empty(first.Errors);

        var files = BinFiles(root);
        Assert.Equal(2, files.Length);
        foreach (var bin in files)
        {
            // The .bin is exactly what the device gave, stored under its hash, with the metadata next to it.
            string hash = Path.GetFileNameWithoutExtension(bin);
            var stored = (await device.ListMoviesAsync(Ct)).Select(m => device.DownloadMovieAsync(m.MovieId, Ct).Result!)
                .Single(m => MovieBackup.Hash(m) == hash);
            Assert.Equal(stored.RawFrames, File.ReadAllBytes(bin));
            Assert.Contains($"\"Fps\": {stored.Info.Fps}", File.ReadAllText(Path.ChangeExtension(bin, ".json")));
            File.SetLastWriteTimeUtc(bin, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)); // a rewrite would change this
        }

        var second = await new MovieBackup(root).BackupAsync(device, device, Ct);
        Assert.Equal(new { Saved = 0, AlreadyPresent = 2, NotDownloadable = 0 }, new { second.Saved, second.AlreadyPresent, second.NotDownloadable });
        Assert.Empty(second.Errors);
        Assert.All(files, bin => Assert.Equal(2020, File.GetLastWriteTimeUtc(bin).Year));
        Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
    });

    [Fact]
    public Task Backup_RenamedMovie_NotDuplicated_IndexHasAlias() => WithRoot(async root =>
    {
        await using var device = TwoMovies();
        var backup = new MovieBackup(root);
        await backup.BackupAsync(device, device, Ct);
        var before = backup.Index.Single(e => e.MovieName == "Snow");

        device.Movies[0] = device.Movies[0] with { Name = "Blizzard" };
        var report = await backup.BackupAsync(device, device, Ct);

        Assert.Equal(2, report.AlreadyPresent);
        Assert.Equal(2, BinFiles(root).Length);
        Assert.Equal(2, backup.Index.Count);
        var after = backup.Index.Single(e => e.Hash == before.Hash);
        Assert.Equal("Blizzard", after.MovieName);
        Assert.Equal(["Snow"], after.PreviousNames);
        Assert.Equal(before.FirstSeen, after.FirstSeen);
        Assert.True(after.LastSeen >= before.LastSeen);
        Assert.Equal(("tree", "tree"), (after.DeviceId, after.DeviceName));

        // Deleted and stored again under another name and id: still the same content on the same device.
        var snow = device.Movies[0];
        device.Movies.RemoveAt(0);
        device.AddMovie("Storm", snow.Frames, snow.Fps);
        await backup.BackupAsync(device, device, Ct);
        Assert.Equal(2, backup.Index.Count);
        Assert.Equal(["Snow", "Blizzard"], backup.Index.Single(e => e.MovieName == "Storm").PreviousNames);

        // A changed movie is a new version; the old one stays in the backup.
        device.Movies[0] = device.Movies[0] with { Frames = Movie(0.5f) };
        report = await backup.BackupAsync(device, device, Ct);
        Assert.Equal((1, 1), (report.Saved, report.AlreadyPresent));
        Assert.Equal(3, BinFiles(root).Length);
        Assert.Equal(3, backup.Index.Count);

        // The same movie on a second device is stored once and listed for both.
        await using var window = new VirtualDevice("window", 2);
        window.AddMovie("Snow", snow.Frames, snow.Fps);
        report = await backup.BackupAsync(window, window, Ct);
        Assert.Equal((0, 1), (report.Saved, report.AlreadyPresent));
        Assert.Equal(3, BinFiles(root).Length);
        Assert.Equal(["tree", "window"], backup.Index.Where(e => e.Hash == before.Hash).Select(e => e.DeviceId));
    });

    [Fact]
    public Task Backup_CorruptStoredFile_Rewritten() => WithRoot(async root =>
    {
        await using var device = TwoMovies();
        await new MovieBackup(root).BackupAsync(device, device, Ct);
        string bin = BinFiles(root)[0];
        var good = File.ReadAllBytes(bin);
        File.WriteAllBytes(bin, [.. good.Take(good.Length - 1)]);

        var report = await new MovieBackup(root).BackupAsync(device, device, Ct);

        Assert.Equal((1, 1), (report.Saved, report.AlreadyPresent));
        Assert.Empty(report.Errors);
        Assert.Equal(good, File.ReadAllBytes(bin));
    });

    [Fact]
    public Task Backup_NotDownloadable_Reported() => WithRoot(async root =>
    {
        await using var device = TwoMovies();
        device.Movies[1] = device.Movies[1] with { Downloadable = false };
        var backup = new MovieBackup(root);

        var report = await backup.BackupAsync(device, device, Ct);

        Assert.Equal(new BackupReport(1, 0, 1, []), report with { Errors = [] });
        Assert.Empty(report.Errors);
        Assert.Equal("Snow", Assert.Single(backup.Index).MovieName);
    });

    [Fact]
    public Task Backup_OneMovieFails_OthersSaved() => WithRoot(async root =>
    {
        await using var device = TwoMovies();

        var report = await new MovieBackup(root).BackupAsync(device, new FailingStorage(device, "Snow"), Ct);

        Assert.Equal((1, 0, 0), (report.Saved, report.AlreadyPresent, report.NotDownloadable));
        string error = Assert.Single(report.Errors);
        Assert.Contains("Snow", error);
        Assert.Contains("connection lost", error);
    });

    [Fact]
    public Task Backup_Cancelled_Throws() => WithRoot(async root =>
    {
        await using var device = TwoMovies();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MovieBackup(root).BackupAsync(device, device, cts.Token));
    });

    [Fact]
    public Task Index_RoundTrip_AndRejectsNewerVersion() => WithRoot(async root =>
    {
        Assert.Empty(new MovieBackup(root).Index); // nothing saved yet

        await using var device = TwoMovies();
        var backup = new MovieBackup(root);
        await backup.BackupAsync(device, device, Ct);
        device.Movies[0] = device.Movies[0] with { Name = "Blizzard" };
        await backup.BackupAsync(device, device, Ct);

        string path = Path.Combine(root, "index.json");
        Assert.Contains("\"Version\": 1", File.ReadAllText(path));
        var loaded = new MovieBackup(root).Index;
        Assert.Equal(backup.Index.Select(e => e with { PreviousNames = [] }), loaded.Select(e => e with { PreviousNames = [] }));
        Assert.Equal(["Snow"], loaded.Single(e => e.MovieName == "Blizzard").PreviousNames);

        File.WriteAllText(path, "{ \"Version\": 2, \"Entries\": [] }");
        var e = Assert.Throws<InvalidDataException>(() => new MovieBackup(root));
        Assert.Contains("version 2", e.Message);

        foreach (var broken in new[] { "not json", "null", "", "{ \"Entries\": 5 }" })
        {
            File.WriteAllText(path, broken);
            Assert.Throws<InvalidDataException>(() => new MovieBackup(root));
        }
    });
}
