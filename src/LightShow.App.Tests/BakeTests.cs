using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;
using LightShow.Twinkly;
using Microsoft.Extensions.Time.Testing;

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
        _service = new BakeService(_ws, session, new OutputEngine(session, post: a => a()));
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

        /// <summary>If set, connecting waits for it; <see cref="Connecting"/> says that it got there.</summary>
        public TaskCompletionSource? ConnectGate;
        public TaskCompletionSource Connecting { get; } = new();
        public async Task ConnectAsync(CancellationToken ct = default)
        {
            Connecting.TrySetResult();
            if (ConnectGate != null) await ConnectGate.Task;
        }
        public Task SendFrameAsync(ReadOnlyMemory<Rgb> frame, CancellationToken ct = default) => Task.CompletedTask;
        /// <summary>The device refuses the frames after it made the movie's entry.</summary>
        public bool RefusesUpload;
        /// <summary>If set, the upload waits for it: the bake is running meanwhile.</summary>
        public TaskCompletionSource? Gate;
        public async Task UploadMovieAsync(IReadOnlyList<Rgb[]> frames, double fps, CancellationToken ct = default)
        {
            if (Gate != null) await Gate.Task;
            if (RefusesUpload)
            {
                Space = Space with { MovieCount = Space.MovieCount + 1 };
                throw new InvalidOperationException("device error 1104");
            }
            Log.Add("upload " + UploadName);
            BackupAtUpload = [.. new MovieBackup(ws.BackupFolder).Index];
            (Uploaded, UploadedFps) = (frames, fps);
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

        Assert.Contains("3 s at 14 frames per second is 42 frames and needs room for 48 (devices use some on top), but 'Lights b' has room for only 30", e.Message);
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

        var e = await Assert.ThrowsAnyAsync<IOException>(() => Bake(inst));

        Assert.Contains("The backup of the movie for 'Lights a' could not be saved, so it was not uploaded", e.Message);
        Assert.Empty(_net["a"].Log);
    }

    [Fact]
    public async Task The_reserve_is_a_tenth_and_at_least_six_frames()
    {
        Assert.Equal(6, BakeService.Reserve(36)); // the measured case: 36 frames took 41
        Assert.Equal(100, BakeService.Reserve(1000));
        var inst = Installation("a");
        _net["a"].Space = new MovieSpace(FreeFrames: 47, MovieCount: 0, MaxMovies: 55); // 42 frames + 6 do not fit
        var rooms = await _service.ConnectAsync(inst, Ct);
        Assert.NotNull(BakeService.Problem(0, 3, 14, rooms));
        Assert.Null(BakeService.Problem(0, 3, 14, [rooms[0] with { Space = new MovieSpace(48, 0, 55) }]));
    }

    [Fact]
    public async Task When_one_device_refuses_the_movie_none_is_started_and_the_message_says_who_has_it()
    {
        var inst = Installation("a", "b", "c");
        _net["b"].RefusesUpload = true;

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Bake(inst));

        Assert.Contains("The backup of 'Test movie' is saved, but 'Lights b' did not take the movie: device error 1104", e.Message);
        Assert.Contains("left an empty movie on the device", e.Message);
        Assert.Contains("Already stored on 'Lights a', which keep it. No device was started.", e.Message);
        Assert.Equal(["upload Test movie"], _net["a"].Log); // not played
        Assert.Empty(_net["c"].Log);
        Assert.Equal(["a", "b"], new MovieBackup(_ws.BackupFolder).Index.Select(x => x.DeviceId));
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

    /// <summary>The Bake screen over an installation, with the saved show "Xmas" open (as picked in the top bar).</summary>
    private BakeViewModel ViewModel(Installation inst)
    {
        _ws.SaveInstallation("inst", inst);
        _ws.SaveShow("Xmas", new Show
        {
            Scenes = [RedScene],
            Timelines = [new Timeline { Name = "Song", Length = 42, Tracks = [new Track { Clips = [new Clip { Duration = 42, Content = new Solid { Color = Red } }] }] }],
        });
        var document = new ShowDocument(_ws, new FakeTimeProvider(), a => a());
        document.Open("Xmas");
        return new BakeViewModel(_ws, new AppSettings(), _service, document);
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
    public async Task The_open_show_is_baked_as_it_is_on_the_editing_screens_not_as_it_was_saved()
    {
        var inst = Installation("a");
        _ws.SaveInstallation("inst", inst);
        _ws.SaveShow("Xmas", new Show { Scenes = [RedScene] });
        var document = new ShowDocument(_ws, new FakeTimeProvider(), a => a());
        document.Open("Xmas");
        document.Show.Scenes[0].Layers[0].Content = new Solid { Color = new Rgb(0, 0, 1) }; // edited, not saved
        document.Touch();
        var vm = new BakeViewModel(_ws, new AppSettings(), _service, document);
        Assert.Contains("unsaved changes", vm.Status);
        vm.To = 1;

        await vm.BakeCommand.ExecuteAsync(null);

        Assert.Contains("is stored and playing", vm.Status);
        Assert.All(_net["a"].Uploaded!, frame => Assert.All(frame, c => Assert.Equal(new Rgb(0, 0, 1), c)));

        // A show that was never saved can be baked too.
        document.New();
        document.Name = "Fresh";
        document.Show.Scenes.Add(RedScene);
        vm.Entered();
        Assert.Equal(["Scene: Red"], vm.Sources.Select(s => s.Text));
    }

    [Fact]
    public void Bake_follows_the_show_opened_in_the_top_bar()
    {
        var vm = ViewModel(Installation("a"));
        Assert.Equal(["Scene: Red", "Timeline: Song"], vm.Sources.Select(s => s.Text));
        _ws.SaveShow("Other", new Show { Timelines = [new Timeline { Name = "Song 2", Length = 7 }] });

        vm.Document.Open("Other"); // no Entered: the screen may be the one showing

        Assert.Equal(["Timeline: Song 2"], vm.Sources.Select(s => s.Text));
        Assert.Equal(7, vm.To);
    }

    [Fact]
    public void The_unsaved_changes_remark_goes_when_the_show_is_saved()
    {
        var vm = ViewModel(Installation("a"));
        Assert.Equal("", vm.Status);
        vm.Document.Touch(); // edited on another screen
        vm.Entered();
        Assert.Contains("unsaved changes", vm.Status);
        vm.Document.Save(); // from the top bar
        Assert.Equal("", vm.Status);
        vm.Entered();
        Assert.Equal("", vm.Status);
    }

    [Fact]
    public async Task While_a_bake_runs_the_top_bars_picker_is_off_on_the_bakes_screens()
    {
        var vm = ViewModel(Installation("a"));
        var effects = new EffectTestViewModel(_ws, new AppSettings(), new OutputEngine(new DeviceSession((_, address) => _net[address]), post: a => a()), document: vm.Document);
        var shell = new ViewModels.ShellViewModel([vm, new BackupPageViewModel(vm), effects], new StartupInfo());
        var gate = _net["a"].Gate = new TaskCompletionSource();
        vm.To = 1;
        Assert.True(shell.CanPickInstallation);

        var bake = vm.BakeCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);
        Assert.False(shell.CanPickInstallation);
        shell.CurrentPage = shell.Pages[1]; // Backup: the same selection
        Assert.False(shell.CanPickInstallation);
        shell.CurrentPage = shell.Pages[2]; // another screen picks for itself
        Assert.True(shell.CanPickInstallation);
        shell.CurrentPage = shell.Pages[0];
        bool raised = false;
        shell.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(shell.CanPickInstallation);
        gate.SetResult();
        await bake;
        Assert.True(raised && shell.CanPickInstallation);
    }

    [Fact]
    public async Task A_show_opened_while_a_bake_runs_is_taken_up_when_the_bake_is_done_and_the_top_bar_does_not_offer_it()
    {
        var vm = ViewModel(Installation("a"));
        var effects = new EffectTestViewModel(_ws, new AppSettings(), new OutputEngine(new DeviceSession((_, address) => _net[address]), post: a => a()), document: vm.Document);
        var shell = new ViewModels.ShellViewModel([effects, vm], new StartupInfo());
        _ws.SaveShow("Other", new Show { Timelines = [new Timeline { Name = "Song 2", Length = 7 }] });
        var gate = _net["a"].Gate = new TaskCompletionSource();
        vm.To = 1;
        Assert.True(shell.CanChangeShow);

        var bake = vm.BakeCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);
        Assert.False(shell.CanChangeShow); // New and Open are off in the top bar
        vm.Document.Open("Other"); // all the same, e.g. the restore offered at the start
        Assert.Equal(["Scene: Red", "Timeline: Song"], vm.Sources.Select(s => s.Text));
        Assert.Equal(1, vm.To);
        gate.SetResult();
        await bake;

        Assert.Contains("is stored and playing", vm.Status); // of the show that was baked
        Assert.All(_net["a"].Uploaded!, frame => Assert.All(frame, c => Assert.Equal(Red, c)));
        Assert.True(shell.CanChangeShow);
        Assert.Equal(["Scene: Scene 1", "Timeline: Song 2"], vm.Sources.Select(s => s.Text)); // the Effects screen gives a show its first scene
        Assert.Equal(10, vm.To); // the stretch starts over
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

        string bakeSaid = vm.Status;
        await vm.BackUpCommand.ExecuteAsync(null);

        Assert.Contains("'Lights a': 0 saved, 0 already in the backup, 1 not downloadable.", vm.BackupStatus);
        Assert.Contains("movies made in other apps are not backed up", vm.BackupStatus);
        Assert.Equal(bakeSaid, vm.Status); // the Bake screen's line is its own
        Assert.Empty(vm.Backup.Entries);
    }

    [AvaloniaFact]
    public async Task The_backup_page_lists_the_backup_and_copies_from_the_devices()
    {
        var bake = ViewModel(Installation("a"));
        _ws.SaveInstallation("other", Installation("b"));
        var page = new BackupPageViewModel(bake);
        Assert.Equal(("Backup", "Output"), (page.Title, page.Group));
        page.Entered(); // reads the installations and the backup again
        Assert.Same(bake.Installations, page.Installations);
        Assert.Equal(2, page.Installations.Count);
        Assert.Equal("No movies are backed up yet.", page.Bake.Backup.Summary);

        // One selection for both pages; the top bar hears of it from the page that is showing.
        var raised = new List<string?>();
        page.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        page.Selected = page.Installations.Single(i => i.Id == "inst");
        Assert.Same(page.Selected, bake.Selected);
        bake.Selected = bake.Installations.Single(i => i.Id == "other");
        Assert.Same(bake.Selected, page.Selected);
        Assert.Contains(nameof(BackupPageViewModel.Selected), raised);
        page.Selected = page.Installations.Single(i => i.Id == "inst");

        await page.Bake.BackUpCommand.ExecuteAsync(null);

        Assert.Contains("'Lights a': 0 saved, 0 already in the backup, 1 not downloadable.", page.Bake.BackupStatus);
        Assert.Contains("movies made in other apps are not backed up", page.Bake.BackupStatus);

        // The page shows the backup's own line, not what the Bake screen says about the show.
        var window = new Window { Width = 900, Height = 700, Content = new BackupView { DataContext = page } };
        window.Show();
        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains(page.Bake.BackupStatus, texts);
        await page.Bake.CheckCommand.ExecuteAsync(null);
        Assert.NotEqual("", page.Bake.Status);
        Assert.DoesNotContain(page.Bake.Status, window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
    }

    [AvaloniaFact]
    public void The_bake_screen_shows_its_numbers()
    {
        var vm = ViewModel(Installation("a"));
        vm.To = 7.5;
        var window = new Window { Width = 900, Height = 700, Content = new BakeView { DataContext = vm } };
        window.Show();

        Assert.Empty(window.GetVisualDescendants().OfType<NumericUpDown>());
        TextBox Box(string name) => window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == name);
        Assert.False(Box("From").IsEnabled); // a scene always starts at 0: From is not asked
        vm.SelectedSource = vm.Sources.First(s => s.Timeline != null);
        vm.To = 7.5;
        Dispatcher.UIThread.RunJobs();
        Assert.True(Box("From").IsEnabled);
        void Type(string name, string text)
        {
            var box = Box(name);
            box.Focus();
            box.Text = text;
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
        }

        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Type("To", "8,25"); // shown again in the user's format
            Assert.Equal(["0", "8,25", "20"], new[] { "From", "To", "Fps" }.Select(n => Box(n).Text));
            Type("From", "2,5");
            Assert.Equal(2.5, vm.From);
            Type("From", "1.5"); // a point is a decimal point, not a thousands separator
            Assert.Equal(1.5, vm.From);
            Type("Fps", "12");
            Assert.Equal(12, vm.Fps);

            // What cannot be: brought back into what can.
            Type("From", "-3");
            Assert.Equal((0d, "0"), (vm.From, Box("From").Text));
            Type("To", "-1");
            Assert.Equal(0, vm.To);
            Type("Fps", "99");
            Assert.Equal((60d, "60"), (vm.Fps, Box("Fps").Text));
            Type("Fps", "0");
            Assert.Equal(1, vm.Fps);
            Type("Fps", "abc"); // no number: the value stays
            Assert.Equal(1, vm.Fps);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
        Assert.Equal(["s", "s"], window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("unit")).Select(t => t.Text));
        Assert.Empty(window.GetVisualDescendants().OfType<CheckBox>()); // packages are in Settings, the backup has its own screen
    }

    [AvaloniaFact]
    public void The_settings_screen_offers_what_can_go_into_a_package()
    {
        ViewModel(Installation("a"));
        var vm = new SettingsViewModel(_ws, new AppSettings());
        vm.Entered();
        var window = new Window { Width = 900, Height = 700, Content = new LightShow.App.Views.SettingsView { DataContext = vm } };
        window.Show();

        var boxes = window.GetVisualDescendants().OfType<CheckBox>().ToList();
        Assert.Equal(["Installation: Installation", "Show: Xmas", "Include music files", "Add the package's devices"], boxes.Select(c => c.Content));
        Assert.Equal(2, boxes.Count(c => c.IsChecked == true)); // installation + show; music and adding devices are opt-in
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
    public void Export_leaves_out_what_the_import_refuses_and_the_import_takes_the_rest()
    {
        var inst = Installation("a");
        inst.DeviceGroups[new string('g', 80)] = ["a"]; // saved before names were limited
        _ws.SaveInstallation("inst", inst);
        string longShow = new('s', 70), joiner = "so\u200Dng.mp3";
        _ws.SaveShow(longShow, new Show { Scenes = [RedScene] });
        _ws.SaveShow("Xmas", new Show { Scenes = [RedScene] });
        File.WriteAllText(Path.Combine(_ws.MusicFolder, joiner), "la");
        File.WriteAllText(Path.Combine(_ws.MusicFolder, "ok.mp3"), "la");
        var zip = new MemoryStream();

        var left = ProjectPackage.Export(_ws, _ws.InstallationIds(), _ws.ShowNames(), true, zip);
        zip.Position = 0;
        var other = Workspace.Open(Path.Combine(_root, "other"));
        ProjectPackage.Import(other, zip); // does not throw

        Assert.Equal(["Xmas"], other.ShowNames());
        Assert.Equal(["ok.mp3"], Directory.EnumerateFiles(other.MusicFolder).Select(Path.GetFileName));
        Assert.Single(other.InstallationIds());
        Assert.All(other.LoadInstallation("inst").DeviceGroups.Keys, g => Assert.True(g.Length <= 64));
        Assert.Contains(left, l => l.Contains("Show") && l.Contains(new string('s', 20)));
        Assert.Contains(left, l => l.Contains("so"));
    }

    [Fact]
    public void A_package_brings_installation_show_devices_analysis_and_music_to_another_workspace()
    {
        var inst = Installation("a");
        inst.Name = "Tree";
        _ws.SaveInstallation("inst", inst);
        string song = Path.Combine(_ws.MusicFolder, "song.mp3");
        File.WriteAllText(song, "la la");
        File.WriteAllText(Path.Combine(_ws.MusicFolder, "notes.txt"), "not music: stays here");
        _ws.SaveShow("Xmas", new Show { Scenes = [RedScene], Timelines = [new Timeline { Name = "Song", MusicPath = song }] });
        MusicAnalysisStore.Save(new MusicAnalysis { Beats = [1, 2] }, Path.Combine(_ws.MusicFolder, "ABC.analysis.json"));
        var other = Workspace.Open(Path.Combine(_root, "other"));

        var report = ProjectPackage.Import(other, Export(music: true), addDevices: true);

        Assert.Equal(["Music 'song.mp3'.", "Installation 'Tree'.", "  Its device 'Lights a' is expected at a and was added to the device list.", "Show 'Xmas'."], report);
        Assert.False(File.Exists(Path.Combine(other.MusicFolder, "notes.txt")));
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

        // Without the music only its analysis travels; the show says its music is missing instead of keeping a path
        // from another computer. Devices are only added to the device list when asked for.
        var third = Workspace.Open(Path.Combine(_root, "third"));
        report = ProjectPackage.Import(third, Export());
        Assert.Equal(["ABC.analysis.json"], Directory.GetFiles(third.MusicFolder).Select(Path.GetFileName));
        Assert.Null(third.LoadShow("Xmas").Timelines[0].MusicPath);
        Assert.Contains("  The music of 'Xmas' is not in the package: pick it again on the Show screen.", report);
        Assert.Contains("  Its device 'Lights a' is expected at a; it is not in the device list.", report);
        Assert.Empty(third.LoadRegistry().Devices);
    }

    [Fact]
    public void A_package_carries_the_designed_effects_of_its_shows()
    {
        var design = new DesignedEffect
        {
            Name = "Glow", Description = "Mine",
            Layers = [new Layer { Content = new HeightGradient { PaletteName = "param:glow" } }],
            Params = [new DesignParam { Name = "speed", Label = "Speed", Max = 4, Unit = "×" }, new DesignParam { Name = "glow", Type = DesignParamType.Palette, Palette = "Ice" }],
        };
        var use = new DesignedEffectInstance { DefinitionId = design.Id, Palettes = { ["glow"] = "Fire" } };
        use.Params["speed"] = new ConstantParam(2);
        _ws.SaveShow("Xmas", new Show
        {
            Designs = [design],
            Timelines = [new Timeline { Name = "Song", Length = 10, Tracks = [new Track { Name = "Track 1", Clips = [new Clip { Duration = 2, Content = use }] }] }],
        });
        var other = Workspace.Open(Path.Combine(_root, "other"));

        Assert.Equal(["Show 'Xmas'."], ProjectPackage.Import(other, Export()));

        var show = other.LoadShow("Xmas");
        var there = Assert.Single(show.Designs);
        Assert.Equal((design.Id, "Glow", "Mine"), (there.Id, there.Name, there.Description));
        Assert.Equal([("speed", "Speed", DesignParamType.Number, 4f, "×"), ("glow", "", DesignParamType.Palette, 1f, "")],
            there.Params.Select(p => (p.Name, p.Label, p.Type, p.Max, p.Unit)));
        Assert.Equal("Ice", there.Params[1].Palette);
        Assert.Equal("param:glow", Assert.IsType<HeightGradient>(Assert.Single(there.Layers).Content).PaletteName);
        var clip = Assert.IsType<DesignedEffectInstance>(show.Timelines[0].Tracks[0].Clips[0].Content);
        Assert.Equal((design.Id, new ConstantParam(2), "Fire"), (clip.DefinitionId, clip.Params["speed"], clip.Palettes["glow"]));
    }

    [Theory]
    [InlineData(@"\\192.0.2.1\share\song.mp3", true)]
    [InlineData("//192.0.2.1/share/song.mp3", true)]
    [InlineData(@"\\?\UNC\192.0.2.1\share\song.mp3", true)] // the device-path spellings of the same share
    [InlineData(@"\\.\UNC\192.0.2.1\share\song.mp3", true)]
    [InlineData(@"\??\UNC\192.0.2.1\share\song.mp3", true)]
    [InlineData(@"/??/UNC/192.0.2.1/share/song.mp3", true)]
    [InlineData(@"\/192.0.2.1\share\song.mp3", true)]
    [InlineData("file://192.0.2.1/share/song.mp3", true)]
    [InlineData(@"C:\Users\someone\secret.mp3", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("song.mp3", false)]
    [InlineData(@"music\song.mp3", false)]
    [InlineData("", false)]
    [InlineData("a\0b", false)]
    public void Every_spelling_of_a_path_on_another_computer_counts_as_a_network_path(string path, bool network) =>
        Assert.Equal(network, ProjectPackage.IsNetworkPath(path));

    [Theory]
    [InlineData(@"\\192.0.2.1\share\song.mp3")]
    [InlineData("//192.0.2.1/share/song.mp3")]
    [InlineData(@"C:\Users\someone\secret.mp3")]
    [InlineData("/etc/passwd")]
    public void A_music_path_written_in_an_imported_show_is_dropped(string path)
    {
        Assert.Equal(path.StartsWith(@"\\") || path.StartsWith("//"), ProjectPackage.IsNetworkPath(path));
        _ws.SaveShow("Xmas", new Show { Timelines = [new Timeline { Name = "Song", MusicPath = path, MusicHash = "ABC" }] });
        var other = Workspace.Open(Path.Combine(_root, "other"));

        var report = ProjectPackage.Import(other, Export(music: true));

        Assert.Null(other.LoadShow("Xmas").Timelines[0].MusicPath);
        Assert.Contains("  The music of 'Xmas' is not in the package: pick it again on the Show screen.", report);
    }

    [Fact]
    public void Export_does_not_follow_a_shows_music_path_out_of_the_music_folder()
    {
        string secret = Path.Combine(_root, "secret.mp3"); // any file of this computer a foreign show might name
        File.WriteAllText(secret, "private");
        File.WriteAllText(Path.Combine(_ws.MusicFolder, "mine.mp3"), "la la");
        _ws.SaveShow("Xmas", new Show { Timelines = [new Timeline { Name = "Song", MusicPath = secret }] });

        using var zip = new ZipArchive(Export(music: true));

        Assert.Equal(["shows/Xmas.show.json", "music/mine.mp3"], zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public void A_package_that_unpacks_too_big_or_holds_too_many_files_is_refused()
    {
        string big = new('x', 5000);
        var e = Assert.Throws<InvalidDataException>(() => ProjectPackage.Import(_ws, Zip(("music/a.mp3", big)), maxEntryBytes: 4000));
        Assert.Contains("'music/a.mp3' in the package unpacks to more than", e.Message);
        e = Assert.Throws<InvalidDataException>(() =>
            ProjectPackage.Import(_ws, Zip(("music/a.mp3", big), ("music/b.mp3", big)), maxBytes: 8000, maxEntryBytes: 6000));
        Assert.Contains("The package is bigger than", e.Message);
        e = Assert.Throws<InvalidDataException>(() =>
            ProjectPackage.Import(_ws, Zip([.. Enumerable.Range(0, 2001).Select(i => ($"music/{i}.mp3", ""))])));
        Assert.Contains("holds 2001 files", e.Message);

        Assert.Empty(Directory.GetFiles(_ws.MusicFolder));
        Assert.Empty(Directory.GetDirectories(_ws.Root, ".import-*"));
    }

    [Fact]
    public void An_import_that_fails_while_writing_takes_back_what_it_wrote()
    {
        var inst = Installation("a");
        _ws.SaveInstallation("inst", inst);
        _ws.SaveShow("Xmas", new Show { Scenes = [RedScene] });
        File.WriteAllText(Path.Combine(_ws.MusicFolder, "song.mp3"), "la la");
        var package = Export(music: true);
        var other = Workspace.Open(Path.Combine(_root, "other"));
        Directory.CreateDirectory(other.DevicesPath); // the device list cannot be saved: the last step fails

        Assert.ThrowsAny<Exception>(() => ProjectPackage.Import(other, package, addDevices: true));

        Assert.Empty(other.InstallationIds());
        Assert.Empty(other.ShowNames());
        Assert.Empty(Directory.GetFiles(other.MusicFolder));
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

    private const string Long70 = "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx";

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
    [InlineData("music/evil.exe")]
    [InlineData("music/song.mp3.lnk")]
    [InlineData("installations/" + Long70 + ".json")] // names that are no short line: Linux and Android allow them as file names
    [InlineData("installations/" + Long70 + ".stops.json")]
    [InlineData("installations/a\u0085b.json")]
    [InlineData("shows/" + Long70 + ".show.json")]
    [InlineData("shows/a\u0085b.show.json")]
    [InlineData("shows/a\nb.show.json")]
    [InlineData("music/" + Long70 + Long70 + ".mp3")]
    [InlineData("music/a\u0085b.mp3")]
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

    /// <summary>A stream that can only be read forward, like the one Android's document picker hands out.</summary>
    private sealed class ForwardOnly(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void A_package_carries_the_scan_stops_and_refuses_stops_that_are_drafts_orphans_or_damaged()
    {
        const string id = "inst";
        var inst = Installation("a");
        _ws.SaveInstallation(id, inst);
        var stop = new LightShow.Scanning.StopObservations(640, 480, new Dictionary<int, LightShow.Scanning.Observation> { [0] = new(new(1, 2), 1) }, 0);
        _ws.SaveStops(id, new SavedStops(ScanSolver.Chain(inst), [stop], [10]));
        _ws.SaveStops(id, new SavedStops(ScanSolver.Chain(inst), [stop, stop], [10, 20]), draft: true); // stays at home

        var other = Workspace.Open(Path.Combine(_root, "other"));
        ProjectPackage.Import(other, new ForwardOnly(Export())); // also from a stream that cannot seek
        Assert.Equal([id], other.InstallationIds());
        Assert.Equal(ScanSolver.Chain(inst), other.LoadStops(id)!.Chain);
        Assert.Single(other.LoadStops(id)!.Stops);
        Assert.Null(other.LoadStops(id, draft: true));
        Assert.Empty(Directory.GetDirectories(other.Root, ".import-*"));

        string good = File.ReadAllText(Path.Combine(_ws.InstallationsFolder, id + ".json")), stops = File.ReadAllText(Path.Combine(_ws.InstallationsFolder, id + ".stops.json"));
        var third = Workspace.Open(Path.Combine(_root, "third"));
        foreach (var (name, content, says) in new[]
                 {
                     ("installations/x.stops.draft.json", stops, "does not belong"),
                     ("installations/x.stops.stops.json", stops, "does not belong"),
                     ("installations/NUL.json", good, "does not belong"),
                     ("installations/y.stops.json", stops, "not in it"),
                     ("installations/x.stops.json", "{\"Chain\":null}", "damaged"),
                     ("installations/x.stops.json", "nonsense", "damaged"),
                 })
        {
            var e = Assert.Throws<InvalidDataException>(() => ProjectPackage.Import(third, Zip(("installations/x.json", good), (name, content))));
            Assert.Contains(says, e.Message);
            Assert.Empty(third.InstallationIds());
        }

        var big = Assert.Throws<InvalidDataException>(() => ProjectPackage.Import(third, new ForwardOnly(Export()), maxBytes: 100));
        Assert.Contains("bigger than", big.Message);
        Assert.Empty(Directory.GetDirectories(third.Root, ".import-*"));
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
        ViewModel(Installation("a"));
        var vm = new SettingsViewModel(_ws, new AppSettings(), picker);
        vm.Entered();
        Assert.Equal(["Installation: Installation", "Show: Xmas"], vm.Packages.Choices.Select(c => c.Text));
        vm.Packages.Choices[0].IsOn = false;

        await vm.Packages.ExportCommand.ExecuteAsync(null);
        Assert.Equal("Exported 0 installations and 1 shows.", vm.Packages.Status);

        _ws.DeleteShow("Xmas");
        await vm.Packages.ImportCommand.ExecuteAsync(null);
        Assert.Equal("Imported:\nShow 'Xmas'.", vm.Packages.Status);
        Assert.Equal(["Xmas"], _ws.ShowNames());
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
        var service = new BakeService(_ws, session, new OutputEngine(session, post: a => a()));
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

    [Fact]
    public async Task A_bake_renders_the_show_as_it_was_when_bake_was_pressed()
    {
        var vm = ViewModel(Installation("a"));
        var gate = new TaskCompletionSource();
        _net["a"].ConnectGate = gate;
        vm.SelectedSource = vm.Sources[1]; // the timeline
        vm.To = 1;

        var bake = vm.BakeCommand.ExecuteAsync(null);
        await _net["a"].Connecting.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        ((Solid)vm.Document.Show.Timelines[0].Tracks[0].Clips[0].Content).Color = new Rgb(0, 0, 1); // an edit on the Show screen meanwhile
        gate.SetResult();
        await bake;

        Assert.Contains("is stored and playing", vm.Status);
        Assert.All(_net["a"].Uploaded!, frame => Assert.All(frame, c => Assert.Equal(Red, c)));
    }

    /// <summary>The installation file of a package, with one thing wrong.</summary>
    private string BadInstallation(string row)
    {
        _ws.SaveInstallation("x", Installation("a"));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(_ws.InstallationsFolder, "x.json")))!;
        _ws.DeleteInstallation("x");
        var device = json["Devices"]![0]!;
        var led = json["Leds"]![0]!;
        switch (row)
        {
            case "Leds null": json["Leds"] = null; break;
            case "Devices null": json["Devices"] = null; break;
            case "a null LED": json["Leds"]![0] = null; break;
            case "a null device": json["Devices"]!.AsArray().Add(null); break;
            case "PixelCount 2000000000": device["PixelCount"] = 2000000000; break;
            case "PixelCount 0": device["PixelCount"] = 0; break;
            case "101 devices of 1000":
                json["Leds"] = new System.Text.Json.Nodes.JsonArray();
                var all = new System.Text.Json.Nodes.JsonArray();
                for (int i = 0; i < 101; i++)
                {
                    var d = device.DeepClone();
                    (d["Id"], d["PixelCount"]) = ("d" + i, 1000);
                    all.Add(d);
                }
                json["Devices"] = all;
                break;
            case "LED of an unknown device": led["Ref"]!["DeviceId"] = "zz"; break;
            case "index past the device": led["Ref"]!["LocalIndex"] = Leds; break;
            case "duplicate LED": json["Leds"]![1]!["Ref"]!["LocalIndex"] = 0; break;
            case "address with a space": device["Address"] = "a b"; break;
            case "id with a line break": device["Id"] = "a\nb"; break;
            case "an empty driver": device["Driver"] = ""; break;
            case "null group list": json["DeviceGroups"] = new System.Text.Json.Nodes.JsonObject { ["g"] = null }; break;
            case "group of an unknown device": json["DeviceGroups"] = new System.Text.Json.Nodes.JsonObject { ["g"] = new System.Text.Json.Nodes.JsonArray("zz") }; break;
            case "group name with a line break": json["DeviceGroups"] = new System.Text.Json.Nodes.JsonObject { ["g\nh"] = new System.Text.Json.Nodes.JsonArray("a") }; break;
            case "group name of 65 characters": json["DeviceGroups"] = new System.Text.Json.Nodes.JsonObject { [new string('g', 65)] = new System.Text.Json.Nodes.JsonArray("a") }; break;
            case "position 1e39": led["Position"]!["X"] = 1e39; break;
            default: throw new ArgumentException(row);
        }
        return json.ToJsonString();
    }

    [Theory]
    [InlineData("Leds null")]
    [InlineData("Devices null")]
    [InlineData("a null LED")]
    [InlineData("a null device")]
    [InlineData("PixelCount 2000000000")]
    [InlineData("PixelCount 0")]
    [InlineData("101 devices of 1000")]
    [InlineData("LED of an unknown device")]
    [InlineData("index past the device")]
    [InlineData("duplicate LED")]
    [InlineData("address with a space")]
    [InlineData("id with a line break")]
    [InlineData("an empty driver")]
    [InlineData("position 1e39")]
    [InlineData("null group list")]
    [InlineData("group of an unknown device")]
    [InlineData("group name with a line break")]
    [InlineData("group name of 65 characters")]
    public void A_package_with_bad_installation_data_imports_nothing(string row)
    {
        var other = Workspace.Open(Path.Combine(_root, "other"));
        string bad = BadInstallation(row);

        var e = Assert.Throws<InvalidDataException>(() => ProjectPackage.Import(other, Zip(("installations/x.json", bad)), addDevices: true));

        Assert.EndsWith("Nothing was imported.", e.Message);
        Assert.True(e.Message.Length < 400, e.Message);
        Assert.Empty(other.InstallationIds());
        Assert.Empty(other.LoadRegistry().Devices);
    }

    [Fact]
    public void Imported_names_are_one_line_of_at_most_60_characters()
    {
        string name = new string('n', 300).Insert(10, "\n");
        var inst = Installation("a");
        inst.Name = name;
        inst.Devices[0] = inst.Devices[0] with { Name = name };
        _ws.SaveInstallation("x", inst);
        var other = Workspace.Open(Path.Combine(_root, "other"));

        var report = ProjectPackage.Import(other, Export(), addDevices: true);

        var imported = other.LoadInstallation("x");
        foreach (string text in (string[])[imported.Name, imported.Devices[0].Name, other.LoadRegistry().Devices[0].Name])
        {
            Assert.DoesNotContain('\n', text);
            Assert.InRange(text.Length, 1, 60);
        }
        Assert.All(report, line => Assert.DoesNotContain('\n', line));
        Assert.Equal(Leds, imported.Leds.Count); // the rest came as it was
    }

    [Fact]
    public void A_name_made_unique_stays_within_the_cap()
    {
        string name = new('n', 60), longShow = new('s', 64);
        var inst = Installation("a");
        inst.Name = name;
        _ws.SaveInstallation("x", inst);
        _ws.SaveShow(longShow, new Show { Scenes = [RedScene] });
        var other = Workspace.Open(Path.Combine(_root, "other"));
        var taken = Installation("b"); // another installation of that id and name, and another show of that name, are there already
        taken.Name = name;
        other.SaveInstallation("x", taken);
        other.SaveShow(longShow, new Show { Timelines = [new Timeline { Name = "Song 2", Length = 7 }] });

        ProjectPackage.Import(other, Export());

        Assert.Equal(2, other.InstallationIds().Count);
        Assert.All(other.InstallationIds(), id => Assert.InRange(other.LoadInstallation(id).Name.Length, 1, 60));
        Assert.Equal(2, other.ShowNames().Count);
        Assert.All(other.ShowNames(), n => Assert.InRange(n.Length, 1, 64));
    }

    /// <summary>Whatever the app lets a user name, its own package takes back.</summary>
    [Fact]
    public void A_show_saved_under_a_long_name_with_a_line_break_exports_and_imports()
    {
        var doc = new ShowDocument(_ws, TimeProvider.System, a => a()) { Name = "  " + new string('s', 50) + "\n" + new string('t', 50) + "  " };
        doc.Save();
        var other = Workspace.Open(Path.Combine(_root, "other"));

        ProjectPackage.Import(other, Export());

        Assert.Equal([doc.Name], other.ShowNames());
        Assert.InRange(doc.Name.Length, 60, 64);
        Assert.DoesNotContain('\n', doc.Name);
        Assert.Equal([doc.Name], _ws.ShowNames());
    }

    [Fact]
    public void A_group_renamed_to_a_long_name_survives_export_and_import()
    {
        var inst = Installation("a");
        inst.DeviceGroups["g"] = ["a"];
        _ws.SaveInstallation("x", inst);
        var item = new InstallationItemViewModel(_ws, "x", _ws.LoadInstallation("x"), _ws.LoadRegistry());

        item.Groups.Single().Name = new string('g', 50) + "\n" + new string('h', 50);
        var other = Workspace.Open(Path.Combine(_root, "other"));
        ProjectPackage.Import(other, Export());

        string group = Assert.Single(other.LoadInstallation("x").DeviceGroups.Keys);
        Assert.Equal(64, group.Length);
        Assert.DoesNotContain('\n', group);
    }

    [Fact]
    public async Task A_copied_music_file_with_a_long_name_with_soft_hyphens_survives_export_and_import()
    {
        string path = await StorageFilePicker.CopyMusicAsync(new MemoryStream([1, 2, 3]), _ws.MusicFolder, "a\u00AD" + new string('m', 200) + ".mp3");
        string second = await StorageFilePicker.CopyMusicAsync(new MemoryStream([1, 2, 3]), _ws.MusicFolder, "a\u00AD" + new string('m', 200) + ".mp3");
        var other = Workspace.Open(Path.Combine(_root, "other"));

        ProjectPackage.Import(other, Export(music: true));

        Assert.All((string[])[path, second], p => Assert.InRange(Path.GetFileName(p).Length, 1, 128));
        Assert.Equal(2, Directory.GetFiles(other.MusicFolder, "*.mp3").Length);
        Assert.True(File.Exists(Path.Combine(other.MusicFolder, Path.GetFileName(path))));
    }
}
