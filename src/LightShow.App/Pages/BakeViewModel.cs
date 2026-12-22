using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>A scene or a timeline of the open show, as something to bake.</summary>
public sealed record BakeSource(string Text, Scene? Scene, Timeline? Timeline)
{
    public override string ToString() => Text;
}

/// <summary>Stores a scene or a stretch of a timeline on the devices as a movie and backs up the devices' movies
/// (the latter is shown on the Backup screen, <see cref="BackupPageViewModel"/>). No error leaves this class; they end up in <see cref="Status"/>.</summary>
public sealed partial class BakeViewModel : PageViewModel, IInstallationPage
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly BakeService _service;
    private CancellationTokenSource? _running;
    private string? _source;
    private bool _showChanged; // another show became the open one while a job ran
    private const string AsItIsNow = "it is baked as it is now, not as it was saved.";

    /// <param name="document">The show open on the Show screen (picked in the top bar): it is baked
    /// as it is there, unsaved changes included, also before it was ever saved. Null gives this screen one of its own.</param>
    public BakeViewModel(Workspace workspace, AppSettings settings, BakeService service, ShowDocument? document = null) : base("Bake", "Output")
    {
        _workspace = workspace;
        _settings = settings;
        _service = service;
        Document = document ?? new ShowDocument(workspace);
        Document.Changed += () =>
        {
            if (IsBusy) _showChanged = true; // the job goes on with the show it began with; see Run
            else ShowChanged();
        };
        Document.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShowDocument.IsDirty) && !IsBusy) NoteUnsaved();
        };
        Backup = new BackupViewModel(workspace);
        Refresh();
    }

    /// <summary>The open show: what is baked.</summary>
    public ShowDocument Document { get; }
    public BackupViewModel Backup { get; }

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }
    /// <summary>The scenes and timelines of the open show.</summary>
    public ObservableCollection<BakeSource> Sources { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSceneSource))] public partial BakeSource? SelectedSource { get; set; }
    /// <summary>A scene is picked: it always starts at 0, so From is not asked.</summary>
    public bool IsSceneSource => SelectedSource?.Scene != null;

    /// <summary>The stretch to bake, in seconds. A scene starts at 0, so there <see cref="To"/> is how long it plays before it loops.</summary>
    [ObservableProperty] public partial double From { get; set; }
    [ObservableProperty] public partial double To { get; set; } = 10;
    /// <summary>The most frames per second the user wants; devices may allow less, see <see cref="BakeService.Fps"/>.</summary>
    [ObservableProperty] public partial double Fps { get; set; } = 20;
    [ObservableProperty] public partial string MovieName { get; set; } = "LightShow";

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial double Progress { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    /// <summary>What copying the devices' movies to the backup did: the Backup screen's line, apart from <see cref="Status"/>.</summary>
    [ObservableProperty] public partial string BackupStatus { get; private set; } = "";
    /// <summary>What the devices said about their room for movies, from the last <see cref="CheckCommand"/> or bake.</summary>
    [ObservableProperty] public partial string Room { get; private set; } = "";

    // What is typed is brought into what can be baked (the boxes take any number).
    partial void OnFromChanged(double value)
    {
        if (!(value >= 0)) From = 0;
    }

    partial void OnToChanged(double value)
    {
        if (!(value >= 0)) To = 0;
    }

    partial void OnFpsChanged(double value)
    {
        if (!(value >= 1 && value <= 60)) Fps = Controls.NumberText.Clamp(value, 1, 60);
    }

    public override void Entered() => Refresh();

    [RelayCommand]
    public void Refresh()
    {
        string? current = Selected?.Id;
        try
        {
            InstallationChoice.Reload(Installations, _workspace);
        }
        catch (Exception e) { Status = e.Message; }
        Selected = InstallationChoice.Pick(Installations, _settings.LastInstallationId, current);
        LoadSources(); // the show may have been edited on another screen
        NoteUnsaved();
        Backup.Refresh();
    }

    private void ShowChanged()
    {
        _source = null; // another show: its stretch starts over
        LoadSources();
    }

    /// <summary>Says that the open show has unsaved changes, and stops saying so once it has none.</summary>
    private void NoteUnsaved()
    {
        if (Document.IsDirty) Status = $"'{Document.Name.Trim()}' is open with unsaved changes: " + AsItIsNow;
        else if (Status.EndsWith(AsItIsNow)) Status = "";
    }

    /// <summary>The open show as it is on the Show screen, not as it was last saved.</summary>
    private void LoadSources()
    {
        string? keep = _source;
        Sources.Clear();
        foreach (var s in Document.Show.Scenes) Sources.Add(new BakeSource("Scene: " + s.Name, s, null));
        foreach (var t in Document.Show.Timelines) Sources.Add(new BakeSource("Timeline: " + t.Name, null, t));
        SelectedSource = Sources.FirstOrDefault(s => s.Text == keep) ?? Sources.FirstOrDefault();
    }

    partial void OnSelectedSourceChanged(BakeSource? value)
    {
        if (value == null || value.Text == _source) return; // the same one, read again: the stretch stays
        _source = value.Text;
        From = 0;
        To = value.Timeline is { Length: > 0 } t ? t.Length : 10;
    }

    /// <summary>Asks the devices how much room they have and says whether the movie would fit. Stops the live output.</summary>
    [RelayCommand]
    private Task Check() => Run(async ct =>
    {
        var rooms = await Rooms(ct);
        return BakeService.Problem(From, To, BakeService.Fps(Fps, rooms), rooms) ?? "The movie fits.";
    });

    /// <summary>Renders, backs up, uploads and starts the movie. Stops the live output.</summary>
    [RelayCommand]
    private Task Bake() => Run(async ct =>
    {
        if (SelectedSource is not { } source) throw new InvalidOperationException("The open show has no scene or timeline to bake.");
        var show = Document.Show;
        if (string.IsNullOrWhiteSpace(MovieName)) throw new InvalidOperationException("Give the movie a name.");
        // The bake renders on another thread and goes on when this screen is left: it gets a copy, taken here on
        // the UI thread, so an edit or an undo on the Show screen meanwhile neither breaks it nor gets into the movie.
        int at = source.Timeline != null ? show.Timelines.IndexOf(source.Timeline) : show.Scenes.IndexOf(source.Scene!);
        if (at < 0) throw new InvalidOperationException("The show changed just now. Press Bake again.");
        var copy = System.Text.Json.JsonSerializer.Deserialize<Show>(ShowStore.ToJson(show), EffectJson.Options)!; // ToJson has registered the effects
        var timeline = source.Timeline != null ? copy.Timelines[at] : BakeService.TimelineOf(copy.Scenes[at], To);
        try
        {
            return await _service.BakeAsync(Installation(), copy, timeline, From, To, Fps, MovieName.Trim(), (text, p) => (Status, Progress) = (text, p), ct);
        }
        finally { Backup.Refresh(); }
    });

    /// <summary>Deletes ALL movies on the installation's devices. The view asks the user to confirm first.</summary>
    [RelayCommand]
    private Task ClearAllMovies() => Run(async ct =>
    {
        string done = await _service.ClearAllMoviesAsync(Installation(), ct);
        // What was deleted is said whatever happens next.
        try { await Rooms(ct); }
        catch (Exception e) { done += "\nThe devices' room could not be read again: " + e.Message; }
        return done;
    });

    /// <summary>Copies the devices' movies to the backup folder, as far as the devices give them out.</summary>
    [RelayCommand]
    private Task BackUp() => Run(async ct => await Backup.RunAsync(await _service.ConnectAsync(Installation(), ct), ct), text => BackupStatus = text);

    [RelayCommand]
    private void Cancel() => _running?.Cancel();

    private Installation Installation() => Selected is { } choice
        ? _workspace.LoadInstallation(choice.Id)
        : throw new InvalidOperationException("Pick an installation first (create one on the Installations screen).");

    private async Task<IReadOnlyList<DeviceRoom>> Rooms(CancellationToken ct)
    {
        var rooms = await _service.ConnectAsync(Installation(), ct);
        Room = string.Join("\n", rooms.Select(r => r.Text)) + $"\nMovies are stored at {BakeService.Fps(Fps, rooms)} frames per second." +
               (rooms.Count > 1 ? "\nSeveral devices: each loops its own copy; they are not synchronized and may drift apart." : "");
        return rooms;
    }

    /// <summary>One device job at a time, with <see cref="IsBusy"/>, cancel and its outcome in <see cref="Status"/>.</summary>
    /// <param name="say">Where the job's line goes instead, for a job of the Backup screen.</param>
    private async Task Run(Func<CancellationToken, Task<string>> job, Action<string>? say = null)
    {
        if (IsBusy) return;
        say ??= text => Status = text;
        using var cts = _running = new CancellationTokenSource();
        IsBusy = true;
        Progress = 0;
        say("Connecting…");
        try
        {
            // Held to the end of the job, also if the screen is left meanwhile: another screen that wants the lights
            // is told that Bake has them.
            using var lease = await _service.AcquireAsync(cts.Token);
            say(await job(cts.Token));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { say("Cancelled. A device that already got its movie keeps it."); }
        catch (Exception e) { say(e.Message); }
        finally
        {
            _running = null;
            IsBusy = false;
            if (_showChanged)
            {
                _showChanged = false;
                ShowChanged();
            }
        }
    }
}

/// <summary>The Backup screen: the movie backup of <see cref="BakeViewModel"/>, which runs its device jobs, on a
/// screen of its own. Both screens have one installation selection, one status and one job at a time.</summary>
public sealed class BackupPageViewModel : PageViewModel, IInstallationPage
{
    public BackupPageViewModel(BakeViewModel bake) : base("Backup", "Output")
    {
        Bake = bake;
        bake.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BakeViewModel.Selected)) OnPropertyChanged(nameof(Selected));
        };
    }

    public BakeViewModel Bake { get; }
    public ObservableCollection<InstallationChoice> Installations => Bake.Installations;

    public InstallationChoice? Selected
    {
        get => Bake.Selected;
        set => Bake.Selected = value;
    }

    public override void Entered() => Bake.Refresh();
}

/// <summary>The movie backup: what is in it, and copying the devices' movies into it.</summary>
public sealed partial class BackupViewModel(Workspace workspace) : ObservableObject
{
    /// <summary>Every movie in the backup's index, newest first.</summary>
    public ObservableCollection<BackupEntry> Entries { get; } = [];
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    public void Refresh()
    {
        Entries.Clear();
        try
        {
            foreach (var e in new MovieBackup(workspace.BackupFolder).Index.OrderByDescending(e => e.LastSeen)) Entries.Add(e);
            Summary = Entries.Count == 0 ? "No movies are backed up yet." : $"{Entries.Count} movies in '{workspace.BackupFolder}'.";
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { Summary = e.Message; }
    }

    /// <summary>Backs up the movies of these devices. Says plainly what could not be copied.</summary>
    /// <exception cref="IOException">Another backup kept the folder locked for too long.</exception>
    public async Task<string> RunAsync(IReadOnlyList<DeviceRoom> devices, CancellationToken ct = default)
    {
        var backup = new MovieBackup(workspace.BackupFolder);
        var lines = new List<string>();
        try
        {
            foreach (var d in devices)
            {
                if (d.Device is not IMovieStorage storage)
                {
                    lines.Add($"'{d.Info.Name}' does not list its movies.");
                    continue;
                }
                var r = await backup.BackupAsync(d.Device, storage, ct);
                lines.Add($"'{d.Info.Name}': {r.Saved} saved, {r.AlreadyPresent} already in the backup, {r.NotDownloadable} not downloadable.");
                if (r.NotDownloadable > 0)
                    lines.Add("  This device does not give stored movies back, so they cannot be copied from it. Movies that LightShow " +
                              "bakes are saved here before they are uploaded; movies made in other apps are not backed up.");
                lines.AddRange(r.Errors.Select(e => "  " + e));
            }
        }
        finally { Refresh(); }
        return string.Join("\n", lines);
    }
}

/// <summary>An installation or a show that can go into a package.</summary>
public sealed partial class PackageChoice(bool isShow, string id, string text) : ObservableObject
{
    public bool IsShow => isShow;
    public string Id => id;
    public string Text => text;
    [ObservableProperty] public partial bool IsOn { get; set; } = true;
}

/// <summary>Export and import of <c>.lightshow</c> packages (<see cref="ProjectPackage"/>).</summary>
public sealed partial class PackageViewModel(Workspace workspace, IFilePicker? picker) : ObservableObject
{
    public ObservableCollection<PackageChoice> Choices { get; } = [];
    /// <summary>Also pack the music files, not only their analysis.</summary>
    [ObservableProperty] public partial bool IncludeMusic { get; set; }
    /// <summary>An import also puts the devices of its installations (with the addresses written in the package) into
    /// the device list. The import's report names them either way.</summary>
    [ObservableProperty] public partial bool AddDevices { get; set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";

    public void Refresh()
    {
        var off = Choices.Where(c => !c.IsOn).Select(c => (c.IsShow, c.Id)).ToHashSet();
        Choices.Clear();
        try
        {
            foreach (var c in InstallationChoice.Load(workspace)) Choices.Add(new PackageChoice(false, c.Id, "Installation: " + c.Name));
            foreach (string name in workspace.ShowNames()) Choices.Add(new PackageChoice(true, name, "Show: " + name));
        }
        catch (Exception e) { Status = e.Message; }
        foreach (var c in Choices) c.IsOn = !off.Contains((c.IsShow, c.Id));
    }

    [RelayCommand]
    private async Task Export()
    {
        try
        {
            if (picker == null || await picker.SavePackageAsync("LightShow" + ProjectPackage.Extension) is not { } stream) return;
            await using (stream) await ExportAsync(stream);
        }
        catch (Exception e) { Status = "The package could not be written: " + e.Message; }
    }

    [RelayCommand]
    private async Task Import()
    {
        try
        {
            if (picker == null || await picker.OpenPackageAsync() is not { } stream) return;
            await using (stream) await ImportAsync(stream);
        }
        catch (Exception e) { Status = "The package could not be imported: " + e.Message; }
    }

    public async Task ExportAsync(Stream to)
    {
        var on = Choices.Where(c => c.IsOn).ToList();
        bool music = IncludeMusic;
        var left = await Task.Run(() => ProjectPackage.Export(workspace, on.Where(c => !c.IsShow).Select(c => c.Id), on.Where(c => c.IsShow).Select(c => c.Id), music, to));
        Status = $"Exported {on.Count(c => !c.IsShow)} installations and {on.Count(c => c.IsShow)} shows." + (left.Count > 0 ? "\n" + string.Join("\n", left) : "");
    }

    public async Task ImportAsync(Stream from)
    {
        bool devices = AddDevices;
        var report = await Task.Run(() => ProjectPackage.Import(workspace, from, devices));
        Status = "Imported:\n" + string.Join("\n", report);
        Refresh(); // what came in can go out again
    }
}
