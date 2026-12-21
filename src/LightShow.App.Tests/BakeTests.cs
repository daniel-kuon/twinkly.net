using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Core;
using LightShow.Effects;
using LightShow.Twinkly;

namespace LightShow.App.Tests;

public sealed class BakeTests : IDisposable
{
    private const int Leds = 4;
    private static readonly Rgb Red = new(1, 0, 0);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-bake-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _ws;
    private readonly Dictionary<string, FakeDevice> _net = [];
    private readonly BakeService _service;

    public BakeTests()
    {
        _ws = Workspace.Open(Path.Combine(_root, "ws"));
        var session = new DeviceSession((_, address) => _net[address]);
        _service = new BakeService(_ws, session, new OutputEngine(session));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    /// <summary>A device with a movie list; notes what was done to it, in order.</summary>
    private sealed class FakeDevice(string id, Workspace ws) : ILightDevice, IMovieLibrary, IMovieStorage
    {
        public List<string> Log { get; } = [];
        public MovieSpace Space { get; set; } = new(1000, 2, 55);
        public IReadOnlyList<Rgb[]>? Uploaded;
        public double UploadedFps;
        /// <summary>What the backup held when the upload began.</summary>
        public IReadOnlyList<BackupEntry> BackupAtUpload = [];

        public string Id => id;
        public string Name => id;
        public int PixelCount => Leds;
        public ColorFormat ColorFormat => ColorFormat.Rgb;
        public DeviceCapabilities Capabilities { get; } = new(Realtime: true, MovieUpload: true, MovieCapacityFrames: 1000, MaxFps: 14.87);
        public string UploadName { get; set; } = "?";

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => Task.CompletedTask;
        public Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default)
        {
            Log.Add("upload " + UploadName);
            BackupAtUpload = [.. new MovieBackup(ws.BackupFolder).Index];
            (Uploaded, UploadedFps) = (frames, fps);
            return Task.CompletedTask;
        }
        public Task PlayMovieAsync(CancellationToken ct = default) { Log.Add("play"); return Task.CompletedTask; }
        public Task SetOffAsync(CancellationToken ct = default) { Log.Add("off"); return Task.CompletedTask; }
        public Task<MovieSpace> GetMovieSpaceAsync(CancellationToken ct = default) => Task.FromResult(Space);
        public Task DeleteAllMoviesAsync(CancellationToken ct = default) { Log.Add("delete all"); return Task.CompletedTask; }
        public Task<IReadOnlyList<DeviceMovieInfo>> ListMoviesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DeviceMovieInfo>>([new DeviceMovieInfo("A", "From the Twinkly app", 15, Leds, 10, "rgb_raw")]);
        public Task<DownloadedMovie?> DownloadMovieAsync(string movieId, CancellationToken ct = default) => Task.FromResult<DownloadedMovie?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private Installation Installation(params string[] ids)
    {
        foreach (string id in ids) _net[id] = new FakeDevice(id, _ws);
        return Core.Installation.CreateUnscanned(ids.Select(id => new DeviceInfo(id, "fake", id, "Lights " + id, Leds, ColorFormat.Rgb)));
    }

    private static Scene RedScene => new() { Name = "Red", Layers = [new Layer { Content = new Solid { Color = Red } }] };

    private Task<string> Bake(Installation inst, double seconds = 3, double fps = 20, Show? show = null) =>
        _service.BakeAsync(inst, show ?? new Show(), BakeService.TimelineOf(RedScene, seconds), 0, seconds, fps, "Test movie", ct: Ct);

    [Fact]
    public async Task Bake_saves_the_backup_before_it_uploads_then_plays()
    {
        var inst = Installation("a", "b");

        string done = await Bake(inst);

        foreach (var device in _net.Values)
        {
            Assert.Equal(["upload Test movie", "play"], device.Log);
            // 14.87 frames per second on the device: whole frames, rounded down.
            Assert.Equal(14, device.UploadedFps);
            Assert.Equal(42, device.Uploaded!.Count);
            Assert.All(device.Uploaded, frame => Assert.Equal(Enumerable.Repeat(Red, Leds), frame));

            var entry = Assert.Single(device.BackupAtUpload, e => e.DeviceId == device.Id);
            Assert.Equal("Test movie", entry.MovieName);
            byte[] raw = File.ReadAllBytes(Path.Combine(_ws.BackupFolder, "movies", entry.Hash + ".bin"));
            Assert.Equal(42 * Leds * 3, raw.Length);
            Assert.Equal([255, 0, 0], raw[..3]);
        }
        Assert.Equal(["upload Test movie"], _net["b"].Log[..1]);
        Assert.Contains("not synchronized", done);
    }

    [Fact]
    public async Task Frame_rate_is_the_slowest_of_user_device_and_measured_timing_in_whole_frames()
    {
        var inst = Installation("a");
        var rooms = await _service.ConnectAsync(inst, Ct);
        Assert.Equal(14, BakeService.Fps(20, rooms));
        Assert.Equal(5, BakeService.Fps(5.9, rooms));
        Assert.Equal(1, BakeService.Fps(0.2, rooms));

        // The frame-rate test measured 100 ms for a frame that changes all 4 LEDs.
        var slow = rooms[0] with { Info = rooms[0].Info with { Timing = new FrameCostModel(60, 10, 5, 0) } };
        Assert.Equal(10, BakeService.Fps(20, [slow]));
    }

    [Fact]
    public async Task A_movie_that_does_not_fit_is_refused_with_the_numbers_and_nothing_is_sent()
    {
        var inst = Installation("a", "b");
        _net["b"].Space = new MovieSpace(FreeFrames: 30, MovieCount: 3, MaxMovies: 55);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Bake(inst));

        Assert.Contains("3 s at 14 frames per second is 42 frames, but 'Lights b' has room for only 30", e.Message);
        Assert.Contains("never deletes movies by itself", e.Message);
        Assert.All(_net.Values, d => Assert.Empty(d.Log));
        Assert.Empty(new MovieBackup(_ws.BackupFolder).Index);
    }

    [Fact]
    public async Task A_full_movie_list_is_refused_and_nothing_is_deleted()
    {
        var inst = Installation("a");
        _net["a"].Space = new MovieSpace(FreeFrames: 1000, MovieCount: 55, MaxMovies: 55);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Bake(inst));

        Assert.Contains("already holds 55 movies", e.Message);
        Assert.Empty(_net["a"].Log);
    }

    [Fact]
    public async Task Without_a_backup_there_is_no_upload()
    {
        var inst = Installation("a");
        Directory.Delete(_ws.BackupFolder, true);
        File.WriteAllText(_ws.BackupFolder, "in the way"); // the backup folder cannot be made

        await Assert.ThrowsAnyAsync<IOException>(() => Bake(inst));

        Assert.Empty(_net["a"].Log);
    }

    [Fact]
    public async Task Clearing_movies_happens_only_when_asked_and_says_what_it_did()
    {
        var inst = Installation("a");

        string done = await _service.ClearAllMoviesAsync(inst, Ct);

        Assert.Equal(["delete all"], _net["a"].Log);
        Assert.Contains("All movies on 'Lights a' were deleted", done);
    }

    // ----- view model -----

    private BakeViewModel ViewModel(Installation inst, IFilePicker? picker = null)
    {
        _ws.SaveInstallation("inst", inst);
        _ws.SaveShow("Xmas", new Show
        {
            Scenes = [RedScene],
            Timelines = [new Timeline { Name = "Song", Length = 42, Tracks = [new Track { Clips = [new Clip { Duration = 42, Content = new Solid { Color = Red } }] }] }],
        });
        return new BakeViewModel(_ws, new AppSettings(), _service, picker);
    }

    [Fact]
    public async Task The_screen_offers_scenes_and_timelines_and_bakes_the_chosen_one()
    {
        var vm = ViewModel(Installation("a"));
        Assert.Equal(["Scene: Red", "Timeline: Song"], vm.Sources.Select(s => s.Text));
        Assert.Equal(10, vm.To);
        vm.SelectedSource = vm.Sources[1];
        Assert.Equal(42, vm.To); // the whole timeline
        vm.SelectedSource = vm.Sources[0];
        vm.To = 2;
        vm.MovieName = " Tree ";

        await vm.BakeCommand.ExecuteAsync(null);

        Assert.Contains("'Tree' (28 frames at 14 frames per second) is stored and playing on 'Lights a'", vm.Status);
        Assert.False(vm.IsBusy);
        Assert.Equal(["upload Tree", "play"], _net["a"].Log);
        Assert.Equal("Tree", Assert.Single(vm.Backup.Entries).MovieName);
    }

    [Fact]
    public async Task The_screen_says_what_room_the_devices_have_and_why_a_movie_does_not_fit()
    {
        var vm = ViewModel(Installation("a"));
        _net["a"].Space = new MovieSpace(100, 3, 55);
        vm.To = 5;

        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal("The movie fits.", vm.Status);
        Assert.Contains("Lights a: room for 100 frames, 3 of 55 movies stored, up to 14 frames per second.", vm.Room);
        Assert.Contains("Movies are stored at 14 frames per second.", vm.Room);

        vm.To = 60;
        await vm.BakeCommand.ExecuteAsync(null);
        Assert.Contains("has room for only 100", vm.Status);
        Assert.Empty(_net["a"].Log);
    }

    [Fact]
    public async Task Backup_says_honestly_what_the_device_does_not_give_out()
    {
        var vm = ViewModel(Installation("a"));

        await vm.BackUpCommand.ExecuteAsync(null);

        Assert.Contains("'Lights a': 0 saved, 0 already in the backup, 1 not downloadable.", vm.Status);
        Assert.Contains("movies made in other apps are not backed up", vm.Status);
        Assert.Empty(vm.Backup.Entries);
    }

    [AvaloniaFact]
    public void The_bake_screen_shows_its_numbers()
    {
        var vm = ViewModel(Installation("a"));
        vm.To = 7.5;
        var window = new Window { Width = 900, Height = 700, Content = new BakeView { DataContext = vm } };
        window.Show();

        var numbers = window.GetVisualDescendants().OfType<NumericUpDown>().ToList();
        Assert.Equal([0m, 7.5m, 20m], numbers.Select(n => n.Value));
        numbers[2].Value = 12;
        Assert.Equal(12, vm.Fps);
        Assert.Equal(2, window.GetVisualDescendants().OfType<CheckBox>().Count(c => c.IsChecked == true)); // installation + show, for a package
    }

    // ----- packages -----

    private MemoryStream Export(bool music = false)
    {
        var zip = new MemoryStream();
        ProjectPackage.Export(_ws, _ws.InstallationIds(), _ws.ShowNames(), music, zip);
        zip.Position = 0;
        return zip;
    }

    [Fact]
    public void A_package_brings_installation_show_devices_analysis_and_music_to_another_workspace()
    {
        var inst = Installation("a");
        inst.Name = "Tree";
        _ws.SaveInstallation("inst", inst);
        string song = Path.Combine(_root, "song.mp3");
        File.WriteAllText(song, "la la");
        _ws.SaveShow("Xmas", new Show { Scenes = [RedScene], Timelines = [new Timeline { Name = "Song", MusicPath = song }] });
        MusicAnalysisStore.Save(new MusicAnalysis { Beats = [1, 2] }, Path.Combine(_ws.MusicFolder, "ABC.analysis.json"));
        var other = Workspace.Open(Path.Combine(_root, "other"));

        var report = ProjectPackage.Import(other, Export(music: true));

        Assert.Equal(["Music 'song.mp3'.", "Installation 'Tree'.", "Show 'Xmas'."], report);
        var there = other.LoadInstallation("inst");
        Assert.Equal("Tree", there.Name);
        Assert.Equal(inst.Devices, there.Devices);
        Assert.Equal(Leds, there.Leds.Count);
        Assert.Equal(inst.Devices, other.LoadRegistry().Devices);
        var show = other.LoadShow("Xmas");
        Assert.IsType<Solid>(Assert.Single(Assert.Single(show.Scenes).Layers).Content);
        // The music came along and the show plays it from its new place.
        Assert.Equal(Path.Combine(other.MusicFolder, "song.mp3"), show.Timelines[0].MusicPath);
        Assert.Equal("la la", File.ReadAllText(show.Timelines[0].MusicPath!));
        Assert.Equal([1, 2], MusicAnalysisStore.Load(Path.Combine(other.MusicFolder, "ABC.analysis.json")).Beats);
        Assert.Empty(Directory.GetDirectories(other.Root, ".import-*"));

        // Without the music only its analysis travels.
        var third = Workspace.Open(Path.Combine(_root, "third"));
        ProjectPackage.Import(third, Export());
        Assert.Equal(["ABC.analysis.json"], Directory.GetFiles(third.MusicFolder).Select(Path.GetFileName));
        Assert.Equal(song, third.LoadShow("Xmas").Timelines[0].MusicPath);
    }

    [Fact]
    public void Import_never_overwrites_what_clashes_comes_in_under_a_new_name()
    {
        var inst = Installation("a");
        inst.Name = "Tree";
        _ws.SaveInstallation("inst", inst);
        _ws.SaveShow("Xmas", new Show { Scenes = [RedScene] });
        var package = Export();

        // Unchanged: nothing to do.
        Assert.Equal(["Installation 'Tree' is already here.", "Show 'Xmas' is already here."], ProjectPackage.Import(_ws, package));
        Assert.Equal(["inst"], _ws.InstallationIds());
        Assert.Equal(["Xmas"], _ws.ShowNames());

        // Both were edited here since the export.
        inst.Height = 3;
        _ws.SaveInstallation("inst", inst);
        _ws.SaveShow("Xmas", new Show());
        package.Position = 0;
        ProjectPackage.Import(_ws, package);

        Assert.Equal(["inst", "inst (2)"], _ws.InstallationIds());
        Assert.Equal(3, _ws.LoadInstallation("inst").Height);
        Assert.Equal("Tree (2)", _ws.LoadInstallation("inst (2)").Name);
        Assert.Equal(["Xmas", "Xmas (2)"], _ws.ShowNames());
        Assert.Empty(_ws.LoadShow("Xmas").Scenes);
        Assert.Single(_ws.LoadShow("Xmas (2)").Scenes);
    }

    private static MemoryStream Zip(params (string Name, string Content)[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
                writer.Write(content);
            }
        stream.Position = 0;
        return stream;
    }

    [Theory]
    [InlineData("../evil.json")]
    [InlineData("installations/../../evil.json")]
    [InlineData("installations/..\\..\\evil.json")]
    [InlineData("shows/..\\evil.show.json")]
    [InlineData("music/../../evil.mp3")]
    [InlineData("music/C:evil.mp3")]
    [InlineData("/evil.json")]
    [InlineData("installations/...json")]
    [InlineData("settings.json")]
    [InlineData("backup/index.json")]
    public void A_package_with_a_file_that_would_land_elsewhere_is_refused_whole(string name)
    {
        var inst = Installation("a");
        _ws.SaveInstallation("good", inst);
        string good = File.ReadAllText(Path.Combine(_ws.InstallationsFolder, "good.json"));
        _ws.DeleteInstallation("good");
        string[] before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories);

        var e = Assert.Throws<InvalidDataException>(() => ProjectPackage.Import(_ws, Zip(("installations/good.json", good), (name, good))));

        Assert.Contains("does not belong in a LightShow package", e.Message);
        Assert.Equal(before, Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_package_with_a_damaged_file_or_no_package_at_all_imports_nothing()
    {
        var e = Assert.Throws<InvalidDataException>(() =>
            ProjectPackage.Import(_ws, Zip(("shows/Good.show.json", "{}"), ("installations/x.json", "not json"))));
        Assert.Contains("Nothing was imported", e.Message);
        Assert.DoesNotContain(_root, e.Message);
        Assert.Empty(_ws.ShowNames());
        Assert.Empty(_ws.InstallationIds());

        e = Assert.Throws<InvalidDataException>(() => ProjectPackage.Import(_ws, new MemoryStream("hello"u8.ToArray())));
        Assert.Contains("not a LightShow package", e.Message);
        Assert.Empty(Directory.GetDirectories(_ws.Root, ".import-*"));
    }

    private sealed class FakePicker : IFilePicker
    {
        public MemoryStream Saved = new();
        public Task<string?> PickMusicAsync() => Task.FromResult<string?>(null);
        public Task<Stream?> OpenPackageAsync() => Task.FromResult<Stream?>(new MemoryStream(Saved.ToArray()));
        public Task<Stream?> SavePackageAsync(string suggestedName) => Task.FromResult<Stream?>(Saved = new MemoryStream());
    }

    [Fact]
    public async Task The_screen_exports_what_is_ticked_and_shows_what_an_import_brought()
    {
        var picker = new FakePicker();
        var vm = ViewModel(Installation("a"), picker);
        Assert.Equal(["Installation: Installation", "Show: Xmas"], vm.Packages.Choices.Select(c => c.Text));
        vm.Packages.Choices[0].IsOn = false;

        await vm.Packages.ExportCommand.ExecuteAsync(null);
        Assert.Equal("Exported 0 installations and 1 shows.", vm.Packages.Status);

        _ws.DeleteShow("Xmas");
        await vm.Packages.ImportCommand.ExecuteAsync(null);
        Assert.Equal("Imported:\nShow 'Xmas'.", vm.Packages.Status);
        Assert.Equal(["Xmas"], vm.Shows); // the screen read the workspace again
        Assert.False(vm.Packages.Choices[0].IsOn); // and kept what was unticked

        picker.Saved = new MemoryStream("junk"u8.ToArray());
        await vm.Packages.ImportCommand.ExecuteAsync(null);
        Assert.StartsWith("The package could not be imported: This is not a LightShow package", vm.Packages.Status);
    }

    // ----- real device -----

    /// <summary>Bakes a 3 s scene onto a real controller, plays it, and switches the controller off. Adds ONE movie
    /// ("LightShow test") to the device and deletes none. Skipped unless LIGHTSHOW_TWINKLY_IP is set.</summary>
    [Fact]
    public async Task Hardware_bakes_a_scene_and_the_device_lists_it()
    {
        string? ip = Environment.GetEnvironmentVariable("LIGHTSHOW_TWINKLY_IP");
        Assert.SkipWhen(string.IsNullOrEmpty(ip), "LIGHTSHOW_TWINKLY_IP is not set.");
        void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

        await using var session = new DeviceSession((_, address) => new TwinklyDevice(address, new HttpClient { Timeout = TimeSpan.FromSeconds(10) }));
        var service = new BakeService(_ws, session, new OutputEngine(session));
        var device = await session.ConnectAsync(TwinklyDiscovery.Driver, ip!, ct: Ct);
        try
        {
            var inst = Core.Installation.CreateUnscanned([new DeviceInfo(device.Id, TwinklyDiscovery.Driver, ip!, device.Name, device.PixelCount, device.ColorFormat)]);
            var before = await ((IMovieStorage)device).ListMoviesAsync(Ct);
            var room = (await service.ConnectAsync(inst, Ct))[0];
            Log($"{device.Name}: {device.PixelCount} LEDs, {device.ColorFormat}, {device.Capabilities}; {room.Text}");

            var scene = new Scene { Layers = [new Layer { Content = new Solid { Color = new Rgb(0, 0.3f, 1) } }] };
            Log(await service.BakeAsync(inst, new Show(), BakeService.TimelineOf(scene, 3), 0, 3, 60, "LightShow test", (text, p) => Log($"{p:0.00} {text}"), Ct));

            var after = await ((IMovieStorage)device).ListMoviesAsync(Ct);
            foreach (var m in after) Log(m.ToString());
            Assert.Equal(before.Count + 1, after.Count);
            var movie = Assert.Single(after, m => before.All(b => b.MovieId != m.MovieId));
            int fps = BakeService.Fps(60, [room]);
            Assert.Equal(new DeviceMovieInfo(movie.MovieId, "LightShow test", fps, device.PixelCount, 3 * fps, movie.ByteFormat), movie);
            Log($"Descriptor the device reports for the upload: {movie.ByteFormat}; the backup recorded " +
                $"{device.ColorFormat.ToString().ToLowerInvariant()}_raw");
            Log((await ((IMovieLibrary)device).GetMovieSpaceAsync(Ct)).ToString());
            await Task.Delay(TimeSpan.FromSeconds(5), Ct); // watch it play
        }
        finally
        {
            await device.SetOffAsync(CancellationToken.None);
        }
    }
}
