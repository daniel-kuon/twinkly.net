using System.Collections.ObjectModel;
using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Controls;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <param name="edit">Runs the renaming of the scene, as an edit of the show; null just renames.</param>
public sealed partial class SceneViewModel(Scene scene, Action<Action>? edit = null) : ObservableObject
{
    public Scene Scene => scene;
    [ObservableProperty] public partial string Name { get; set; } = scene.Name;
    partial void OnNameChanged(string value)
    {
        void Rename() => scene.Name = value ?? "";
        if (edit != null) edit(Rename);
        else Rename();
    }
}

/// <summary>The effect editor: a show's scenes, each a stack of layers (effect, parameters, masks, blending), played or
/// previewed on an installation's real lights (through the app's <see cref="OutputEngine"/>) and/or in the 3D view.
/// Nothing lights up before Play or Preview is pressed and Stop switches the lights off; no error leaves this class,
/// they end up in <see cref="Status"/>.</summary>
public sealed partial class EffectTestViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly OutputEngine _output;
    private readonly TimeProvider? _time;
    private readonly Action<Action>? _post;
    private readonly EditorContext _ctx;
    private readonly ShowDocument _document;
    private OutputEngine? _view; // plays for the 3D view only, on virtual devices
    private DeviceSession? _viewSession;
    private Action? _unwatchView;
    private OutputEngine _active; // the engine this screen played on last
    private Show _show = new();
    private bool _connecting, _looping, _playingScene;
    private bool _drawing; // a drawing of the scene's start is on its way
    private LedGeometry? _leds; // the LEDs it is drawn for
    private EffectInfo? _listed;  // the effect list's preview that plays (or is about to)
    private bool _listedWasOn;    // this screen was playing when that began
    private Task _stopping = Task.CompletedTask; // the last Stop, which may still be switching the lights off
    private string? _loadedId; // the installation the editor shows

    /// <param name="time">Clock and <paramref name="post"/> (see <see cref="OutputEngine"/>) for playing in the 3D view only.</param>
    /// <param name="document">The open show, shared with the timeline editor; null gives this one a show of its own.</param>
    public EffectTestViewModel(Workspace workspace, AppSettings settings, OutputEngine output, TimeProvider? time = null,
        Action<Action>? post = null, ShowDocument? document = null) : base("Effects")
    {
        _document = document ?? new ShowDocument(workspace);
        _workspace = workspace;
        _settings = settings;
        _output = _active = output;
        _time = time;
        _post = post;
        _ctx = new EditorContext(settings, change =>
        {
            Operation(_ctx!.Editing, () => Edit(change));
            UpdateHandles();
        }) { MasksChanged = Validate, ClipSeconds = PreviewSeconds, EditDesign = id => DesignRequested?.Invoke(id) };
        _document.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CanUndo) or nameof(CanRedo)) OnPropertyChanged(e.PropertyName);
        };
        Watch(output);
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AppSettings.DisplayUnit)) return;
            OnPropertyChanged(nameof(DisplayUnit));
            RebuildLayers();
        };
        Library = new EffectLibraryViewModel(info => SelectedEffect = info, DropEffect, workspace.Presets, () => SelectedLayer?.Layer.Content, info => _ = PreviewEffect(info),
            () => EditedDesign == null ? _show.Designs : [], () => _show); // the designer lists no designed effects: one cannot hold another
        Library.Seconds = () => _ctx.ClipSeconds;
        SelectedEffect = Effects.FirstOrDefault(e => e.TypeName == "chase") ?? Effects[0];
        _document.Changed += () =>
        {
            _ = Stop(); // what played was of the show before; not awaited: IsPlaying is off at once, the lights follow
            SetShow();
            OnPropertyChanged(nameof(IsDesignUnused));
        };
        SetShow();
        Seed();
        Refresh();
    }

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }

    public ObservableCollection<string> ShowNames { get; } = [];
    /// <summary>The saved show to open with <see cref="LoadShowCommand"/>.</summary>
    [ObservableProperty] public partial string? SelectedShowName { get; set; }
    /// <summary>The name the show is saved under.</summary>
    [ObservableProperty] public partial string ShowName { get; set; } = "";
    /// <summary>What Save, Open or New last did, for the top bar (shown on every screen with a show); null after a failure.</summary>
    [ObservableProperty] public partial string? ShowFileStatus { get; private set; }
    /// <summary>Why Save or Open last failed, for the top bar; null after a success.</summary>
    [ObservableProperty] public partial string? ShowFileError { get; private set; }

    private void Said(string? done, string? error = null)
    {
        (ShowFileStatus, ShowFileError) = (done, error);
        Status = done ?? error ?? "";
    }

    /// <summary>What does not fit the installation, e.g. devices the show uses that it does not have; null if all fits.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }
    /// <summary>"Edit effect…" on a layer: the designed effect of that id is to be opened in the designer.</summary>
    public event Action<string>? DesignRequested;

    public ObservableCollection<SceneViewModel> Scenes { get; } = [];
    [ObservableProperty] public partial SceneViewModel? SelectedScene { get; set; }

    /// <summary>The layers that are edited, bottom first: the selected scene's, or those of <see cref="EditedDesign"/>.</summary>
    public ObservableCollection<LayerViewModel> Layers { get; } = [];
    private List<Layer>? EditedLayers => EditedDesign?.Layers ?? SelectedScene?.Scene.Layers;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Params))] public partial LayerViewModel? SelectedLayer { get; set; }
    /// <summary>The selected layer's effect parameters.</summary>
    public IReadOnlyList<ParamViewModel> Params => SelectedLayer?.Params ?? [];

    /// <summary>The effect <see cref="AddLayerCommand"/> adds.</summary>
    public IReadOnlyList<EffectInfo> Effects => EffectRegistry.All;
    [ObservableProperty] public partial EffectInfo SelectedEffect { get; set; }
    partial void OnSelectedEffectChanged(EffectInfo value) => Library.Show(value);
    /// <summary>The effect list: picking sets <see cref="SelectedEffect"/>, a double click adds it as a layer.</summary>
    public EffectLibraryViewModel Library { get; }

    public ObservableCollection<GroupDefinition> Groups { get; } = [];
    [ObservableProperty] public partial GroupDefinition? SelectedGroup { get; set; }
    /// <summary>Preview <see cref="SelectedGroup"/> instead of the selected layer.</summary>
    [ObservableProperty] public partial bool PreviewGroup { get; set; }

    /// <summary>Play and preview on the real lights. Applies from the next start.</summary>
    [ObservableProperty] public partial bool OnLights { get; set; } = true;
    /// <summary>Show what plays in the 3D view. With <see cref="OnLights"/> off nothing is sent to the lights.</summary>
    [ObservableProperty] public partial bool In3D { get; set; } = true;
    /// <summary>Repeat the preview until it is stopped; off plays it once per press.</summary>
    [ObservableProperty] public partial bool Loop { get; set; } = true;
    /// <summary>Length of a layer's preview. A group plays for its own length.</summary>
    [ObservableProperty] public partial double PreviewSeconds { get; set; } = 5;
    /// <summary>The key strips of the parameters span the preview.</summary>
    partial void OnPreviewSecondsChanged(double value)
    {
        _ctx.ClipSeconds = value;
        foreach (var layer in Layers) layer.SpanChanged();
    }
    /// <summary>Frames per second rendered; applies from the next start.</summary>
    [ObservableProperty] public partial double Fps { get; set; } = 15;
    [ObservableProperty] public partial bool IsPlaying { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Pick an installation, then press Play or Preview.";
    [ObservableProperty] public partial IReadOnlyList<Vector3>? Positions { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<Rgb>? Colors { get; private set; }
    public CoordinateUnit DisplayUnit => _settings.DisplayUnit;
    /// <summary>The installation is a wall: the view shows it straight on.</summary>
    public bool IsFlat => _ctx.Installation?.Mode == ScanMode.Wall2D;
    /// <summary>The places of the selected layer's effect to drag in the view (<see cref="PositionHandles"/>), where they
    /// are when the effect starts.</summary>
    [ObservableProperty] public partial IReadOnlyList<ViewHandle>? Handles { get; private set; }
    /// <summary>The LEDs the selected layer can reach when it starts (<see cref="PositionHandles.Area"/>); null for all.</summary>
    [ObservableProperty] public partial IReadOnlyList<bool>? Area { get; private set; }

    /// <summary>The shapes of the selected layer's masks (<see cref="PositionHandles.MaskLines"/>).</summary>
    [ObservableProperty] public partial IReadOnlyList<ViewLine>? MaskLines { get; private set; }

    // ponytail: this screen keeps no preview time, so handles show and set the start of the effect (local time 0);
    // the Timeline places at the playhead.
    private void UpdateHandles()
    {
        Handles = PositionHandles.Of(SelectedLayer, _ctx.Geometry, 0);
        Area = PositionHandles.Area(SelectedLayer, _ctx.Geometry, Handles);
        MaskLines = PositionHandles.MaskLines(SelectedLayer, _ctx.Geometry, IsFlat);
        DrawStart();
    }

    partial void OnIsPlayingChanged(bool value) => DrawStart();
    partial void OnIn3DChanged(bool value) => DrawStart();

    /// <summary>While nothing plays the view shows how the scene (or the designed effect) starts, drawn here without the lights.</summary>
    private void DrawStart()
    {
        if (_drawing || IsPlaying || !In3D) return;
        _drawing = true; // several changes in a row are one drawing
        (_post ?? (a => Avalonia.Threading.Dispatcher.UIThread.Post(a)))(() =>
        {
            _drawing = false;
            if (IsPlaying) return;
            var scene = EditedDesign is { } design ? DesignScene(design) : SelectedScene?.Scene;
            if (scene == null || _leds is not { } geometry)
            {
                Colors = null;
                return;
            }
            var frame = new Rgb[geometry.Count];
            try
            {
                Edit(() => new ShowRenderer(_show, geometry).RenderScene(scene, 0, MusicFrame.Silent, frame));
                Colors = frame;
            }
            catch (Exception e) { Status = e.Message; }
        });
    }

    /// <summary>A handle was dragged in the view: its position parameters follow. A drag is one undo step.</summary>
    [RelayCommand]
    private void MoveHandle(HandleDrag drag)
    {
        if (SelectedLayer is not { } layer || _ctx.Geometry is not { } geometry) return;
        if (drag.Start) _document.EndStep(); // a step of its own, not one with the handle dragged before
        bool moved = true;
        _document.Operation(layer.Layer, () => moved = PositionHandles.Move(layer, geometry, drag.Index, drag.Position, 0, IsFlat));
        if (!moved && drag.Start) Status = PositionHandles.Refused; // said once per drag
        if (drag.End) _document.EndStep();
    }

    // ----- undo -----

    /// <summary>The open show has a change to take back: one history, shared with the timeline editor (<see cref="ShowDocument"/>).</summary>
    public bool CanUndo => _document.CanUndo;
    public bool CanRedo => _document.CanRedo;

    /// <summary>Runs a change to the show as one undo step. Changes inside it belong to the step; changes of the same
    /// <paramref name="joins"/> that follow each other closely (a slider drag, a turn of the wheel) are one step.</summary>
    private void Operation(object? joins, Action change) => _document.Operation(joins, change, ShowDocument.SameEdit);

    /// <summary>Takes back the last change to the show (up to 50), whichever screen made it.</summary>
    [RelayCommand]
    private void Undo() => Restore(_document.Undo);

    [RelayCommand]
    private void Redo() => Restore(_document.Redo);

    private void Restore(Func<Action<Action>, bool> step)
    {
        int scene = SelectedScene is { } s ? Scenes.IndexOf(s) : 0, layer = SelectedLayer is { } l ? Layers.IndexOf(l) : 0;
        if (!step(Edit)) return;
        // What came back are new objects: the lists are built again, with the selection where it was. A scene or a
        // looping preview that plays goes on with them (as after any change of selection).
        SetShow(scene);
        if (Layers.Count > 0) SelectedLayer = Layers[Math.Clamp(layer, 0, Layers.Count - 1)];
    }

    /// <summary>Changes the show while neither engine renders a frame.</summary>
    private void Edit(Action change)
    {
        lock (_output.Sync)
            if (_view is { } view) lock (view.Sync) change();
            else change();
    }

    /// <returns>Stops watching.</returns>
    private Action Watch(OutputEngine engine)
    {
        void Status()
        {
            if (engine != _active || !IsPlaying || _connecting) return; // another screen's output, or the engine stopping what played before
            this.Status = engine.StatusText;
            if (engine.Status != OutputStatus.Stopped) return;
            IsPlaying = _looping = _playingScene = false; // it stopped by itself
            _listed = null;
        }
        void Frame(Rgb[] frame)
        {
            if (IsPlaying && engine == _active && In3D) Colors = frame;
        }
        engine.StatusChanged += Status;
        engine.FrameRendered += Frame;
        return () =>
        {
            engine.StatusChanged -= Status;
            engine.FrameRendered -= Frame;
        };
    }

    /// <summary>Lets go of the engine that played for the 3D view only (it has stopped by now) and its stand-in devices.</summary>
    private async Task DropViewEngine()
    {
        if (_view is not { } old) return;
        _unwatchView?.Invoke();
        var session = _viewSession;
        Edit(() => _view = null);
        (_viewSession, _unwatchView) = (null, null);
        if (_active == old) _active = _output;
        await old.DisposeAsync();
        if (session != null) await session.DisposeAsync();
    }

    public void Refresh()
    {
        string? current = Selected?.Id;
        try
        {
            InstallationChoice.Reload(Installations, _workspace);
        }
        catch (Exception e) { Status = e.Message; }
        RefreshShowNames();
        var now = InstallationChoice.Pick(Installations, _settings.LastInstallationId, current);
        bool same = Selected == now;
        Selected = now;
        if (same) LoadSelected(); // it may have been edited on another screen
    }

    /// <summary>Reads the names of the saved shows again (the top bar offers them on every screen with a show).</summary>
    public void RefreshShowNames()
    {
        ShowNames.Clear();
        try
        {
            foreach (string name in _document.SavedNames()) ShowNames.Add(name);
        }
        catch (Exception e) { Status = e.Message; }
    }

    public override void Entered()
    {
        Refresh();
        SyncShow();
    }

    /// <summary>Reads again what the timeline part of the Show screen may have changed in the open show (it edits the
    /// same one), and the names of the saved shows.</summary>
    public void SyncShow()
    {
        RefreshShowNames();
        if (!ReferenceEquals(_show, _document.Show) || !_show.Scenes.SequenceEqual(Scenes.Select(s => s.Scene)) || !_show.Groups.SequenceEqual(Groups))
            SetShow(SelectedScene is { } scene ? Scenes.IndexOf(scene) : 0); // undo there brings new objects: the selection stays where it was
        else
        {
            ShowName = _document.Name;
            FollowDesign();
            Library.Reload();
            Validate();
        }
    }

    /// <summary>Leaving the screen stops the output and switches the lights off.</summary>
    public override Task LeaveAsync() => Stop();

    partial void OnSelectedChanged(InstallationChoice? value) => LoadSelected();

    private void LoadSelected()
    {
        if (IsPlaying) return; // the view must keep matching the frames; Play reads it again
        _loadedId = null;
        try
        {
            SetInstallation(Selected is { } choice ? _workspace.LoadInstallation(choice.Id) : null);
            _loadedId = Selected?.Id;
        }
        catch (Exception e) { Status = e.Message; }
    }

    private void SetInstallation(Installation? inst)
    {
        _ctx.Installation = inst;
        var geometry = inst is { Leds.Count: > 0 } ? LedGeometry.From(inst) : null;
        _leds = geometry; // drawn also when all LEDs are in one place, as before a scan
        _ctx.Geometry = geometry != null && geometry.Max != geometry.Min ? geometry : null;
        Positions = inst == null ? null : [.. inst.Leds.Select(l => l.Position)];
        OnPropertyChanged(nameof(IsFlat));
        RebuildLayers();
        UpdateHandles(); // also when the selection stayed empty or the same
        Validate();
    }

    // ----- show and scenes -----

    /// <summary>Asks first if the open show has unsaved changes (<see cref="ShowDocument.ConfirmText"/>).</summary>
    [RelayCommand]
    private Task NewShow() => _document.Discarding("Start a new show anyway?", async () =>
    {
        await Stop();
        _document.New(); // comes back through SetShow
        Seed();
        Said("Started a new show.");
    });

    /// <summary>Gives a show that is still empty one layer to start with.</summary>
    private void Seed()
    {
        if (_show is not { Scenes: [{ Layers.Count: 0 } scene], Timelines: [] or [{ Tracks: [] or [{ Clips.Count: 0 }] }], Groups.Count: 0 }) return;
        scene.Layers.Add(new Layer { Content = SelectedEffect.Create() });
        RebuildLayers();
    }

    /// <summary>Asks first if the open show has unsaved changes.</summary>
    [RelayCommand]
    private Task LoadShow() => SelectedShowName is not { } name ? Task.CompletedTask : _document.Discarding($"Open '{name}' anyway?", async () =>
    {
        await Stop();
        try
        {
            _document.Open(name); // comes back through SetShow
            Said($"Opened '{name}'.");
        }
        catch (Exception e) { Said(null, $"'{name}' could not be opened: {e.Message}"); }
    });

    /// <summary>Asks first if that would replace another saved show.</summary>
    [RelayCommand]
    private Task SaveShow() => _document.Overwriting(() =>
    {
        try
        {
            _document.Save();
            ShowName = _document.Name; // as saved
            if (!ShowNames.Contains(ShowName)) ShowNames.Add(ShowName);
            Said($"Saved '{ShowName}'.");
        }
        catch (Exception e) { Said(null, e.Message); }
        return Task.CompletedTask;
    });

    partial void OnShowNameChanged(string value) => _document.Name = value ?? "";

    /// <summary>Shows the open show (again): its scenes and groups. What was selected stays selected if it is still there.</summary>
    private void SetShow() => SetShow(0);

    /// <param name="sceneAt">The scene to select if the one that was selected is gone.</param>
    private void SetShow(int sceneAt)
    {
        var show = _document.Show;
        var selectedScene = SelectedScene?.Scene;
        string? selectedGroup = SelectedGroup?.Id; // by id: what undo brings back are new objects
        bool previewGroup = PreviewGroup;
        _show = _ctx.Show = show;
        FollowDesign();
        ShowName = _document.Name;
        if (show.Scenes.Count == 0) show.Scenes.Add(new Scene { Name = "Scene 1" });
        Scenes.Clear();
        foreach (var scene in show.Scenes) Scenes.Add(new SceneViewModel(scene, Rename(scene)));
        Groups.Clear();
        foreach (var group in show.Groups) Groups.Add(group);
        SelectedGroup = Groups.FirstOrDefault(g => g.Id == selectedGroup) ?? Groups.FirstOrDefault();
        PreviewGroup = previewGroup && SelectedGroup?.Id == selectedGroup; // a list that was emptied on the way may have cleared it
        SelectedScene = Scenes.FirstOrDefault(s => s.Scene == selectedScene) ?? Scenes[Math.Clamp(sceneAt, 0, Scenes.Count - 1)];
        Library.Reload();
        Validate();
    }

    private Action<Action> Rename(Scene scene) => change => Operation((scene, nameof(Scene.Name)), change);

    [RelayCommand]
    private void AddScene()
    {
        var scene = new Scene { Name = $"Scene {Scenes.Count + 1}" };
        Operation(null, () => _show.Scenes.Add(scene));
        Scenes.Add(new SceneViewModel(scene, Rename(scene)));
        SelectedScene = Scenes[^1];
    }

    [RelayCommand]
    private void RemoveScene()
    {
        if (SelectedScene is not { } scene || Scenes.Count < 2) return; // a show keeps one scene to edit
        int at = Scenes.IndexOf(scene);
        SelectedScene = Scenes[at == 0 ? 1 : at - 1]; // first, so a scene that plays is replaced before it goes
        Operation(null, () => _show.Scenes.Remove(scene.Scene));
        Scenes.Remove(scene);
        Validate();
    }

    partial void OnSelectedSceneChanged(SceneViewModel? value)
    {
        RebuildLayers();
        if (value != null && EditedDesign == null && _playingScene && IsPlaying && !_connecting) _active.Play(value.Scene);
    }

    /// <summary>What the show refers to that is not there: devices and device groups the installation does not have
    /// (they light nothing), and values set on group copies for parameters their group does not expose.</summary>
    private void Validate()
    {
        var tracks = _show.Timelines.Concat(_show.Groups.Select(g => g.Content)).SelectMany(t => t.Tracks).ToList();
        var problems = new List<string>();
        if (_ctx.Installation is { } inst)
        {
            var masks = _show.Scenes.SelectMany(s => s.Layers).Select(l => l.Mask).Concat(tracks.Select(t => t.Mask)).SelectMany(Flatten).ToList();
            string[] devices = [.. masks.SelectMany(m => m is DeviceSetMask set ? set.DeviceIds ?? [] : m is ChainRangeMask chain ? [chain.DeviceId] : [])
                .Where(id => id != null && inst.Devices.TrueForAll(d => d.Id != id)).Distinct()];
            if (devices.Length > 0)
            {
                IReadOnlyList<DeviceInfo> known = [];
                try { known = _workspace.LoadRegistry().Devices; }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { } // ids will do
                problems.Add($"This show uses devices that are not in '{inst.Name}': " +
                             $"{string.Join(", ", devices.Select(id => known.FirstOrDefault(d => d.Id == id)?.Name ?? id))}. They light nothing here.");
            }
            string[] groups = [.. masks.OfType<DeviceGroupMask>().Select(m => m.GroupName).Where(n => n != null && !inst.DeviceGroups.ContainsKey(n)).Distinct()];
            if (groups.Length > 0)
                problems.Add($"'{inst.Name}' has no device group {string.Join(", ", groups.Select(n => $"'{n}'"))}: layers limited to it light nothing here.");
        }

        var contents = _show.Scenes.SelectMany(s => s.Layers).Select(l => l.Content).Concat(tracks.SelectMany(t => t.Clips).Select(c => c.Content)).ToList();
        if (contents.OfType<DesignedEffectInstance>().Any(use => FindDesign(use.DefinitionId) == null))
            problems.Add(DesignedEffectInstance.MissingDesign);
        foreach (var copy in contents.OfType<GroupInstanceEffect>())
            if (_show.Groups.Find(g => g.Id == copy.DefinitionId) is not { } definition)
                problems.Add("A group copy refers to a group that is not in the show; it draws nothing.");
            else if (copy.Overrides.Keys.Where(name => definition.Exposed.TrueForAll(e => e.Name != name)).ToList() is { Count: > 0 } unknown)
                problems.Add($"Group '{definition.Name}' has no adjustable parameter {string.Join(", ", unknown.Select(n => $"'{n}'"))}; the value set on a copy is ignored.");
        Notice = problems.Count == 0 ? null : string.Join("\n", problems.Distinct());

        static IEnumerable<Mask> Flatten(Mask? mask) =>
            mask is AllMask all ? (all.Masks ?? []).SelectMany(Flatten) : mask == null ? [] : [mask];
    }

    // ----- layers -----

    private void RebuildLayers()
    {
        int keep = SelectedLayer is { } selected ? Layers.IndexOf(selected) : 0;
        Layers.Clear();
        // What an editor sets while it is built (a shell's softness is kept above zero) is no undo step and no edit.
        _document.Quiet(() =>
        {
            foreach (var layer in EditedLayers ?? []) Layers.Add(new LayerViewModel(layer, _ctx));
        });
        SelectedLayer = Layers.Count == 0 ? null : Layers[Math.Clamp(keep, 0, Layers.Count - 1)];
    }

    partial void OnSelectedLayerChanged(LayerViewModel? value)
    {
        UpdateHandles();
        if (value != null && EditedDesign == null && _looping && IsPlaying && !_connecting) StartPreview(); // the preview follows the selection
    }

    /// <summary>Adds <see cref="SelectedEffect"/> on top of the layers that are edited.</summary>
    [RelayCommand]
    private void AddLayer()
    {
        if (EditedLayers is not { } layers || SelectedEffect is not { } info) return;
        var layer = new Layer { Content = info.Create() };
        if (EditedDesign != null && layer.Content is GroupInstanceEffect or DesignedEffectInstance)
        {
            Status = "A designed effect cannot contain group copies or other designed effects.";
            return;
        }
        Operation(null, () =>
        {
            Edit(() => layers.Add(layer));
            Layers.Add(new LayerViewModel(layer, _ctx));
        });
        SelectedLayer = Layers[^1];
        Validate();
    }

    /// <summary>An effect double-clicked in the list, or dragged from it, becomes the topmost layer.</summary>
    public void DropEffect(EffectInfo info)
    {
        SelectedEffect = info;
        AddLayer();
    }

    [RelayCommand]
    private void RemoveLayer()
    {
        if (EditedLayers is not { } layers || SelectedLayer is not { } layer) return;
        int at = Layers.IndexOf(layer);
        Operation(null, () => Edit(() => layers.Remove(layer.Layer)));
        Layers.RemoveAt(at);
        SelectedLayer = Layers.Count == 0 ? null : Layers[Math.Min(at, Layers.Count - 1)];
        Validate();
    }

    /// <summary>Moves the selected layer one place towards the top ("1") or the bottom ("-1").</summary>
    [RelayCommand]
    private void MoveLayer(string direction)
    {
        if (EditedLayers is not { } layers || SelectedLayer is not { } layer) return;
        int at = Layers.IndexOf(layer), to = at + int.Parse(direction, System.Globalization.CultureInfo.InvariantCulture);
        if (to < 0 || to >= Layers.Count) return;
        // Layers are drawn by priority, then by place in the list: both are swapped, so the two always change places.
        var other = Layers[to];
        Operation(null, () =>
        {
            Edit(() => (layers[at], layers[to]) = (layers[to], layers[at]));
            (layer.Priority, other.Priority) = (other.Priority, layer.Priority);
        });
        Layers.Move(at, to);
        SelectedLayer = layer;
    }

    // ----- the effect designer -----

    /// <summary>The designed effect whose layers are edited in place of a scene's; null while a scene is.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Designer), nameof(PreviewTip), nameof(IsDesignUnused))] public partial DesignedEffect? EditedDesign { get; private set; }
    /// <summary>What Preview shows: said on its button.</summary>
    public string PreviewTip => EditedDesign == null ? "Show the selected layer (or group) alone" : "Play the whole effect, with the defaults of its parameters";
    /// <summary>The name, description and parameters of <see cref="EditedDesign"/>.</summary>
    public DesignerViewModel? Designer { get; private set; }

    /// <summary>A scene of one layer: a use of <paramref name="d"/> with no values of its own, so its defaults show.</summary>
    public static Scene DesignScene(DesignedEffect d) => new() { Layers = [new Layer { Content = new DesignedEffectInstance { DefinitionId = d.Id } }] };

    /// <summary>The design of the open show with that id, or null.</summary>
    public DesignedEffect? FindDesign(string? id) => _show.Designs.Find(d => d?.Id == id);

    /// <summary>Edits the layers and parameters of <paramref name="design"/> (null: a scene's layers again). What plays
    /// stops first; nothing is lit by this.</summary>
    /// <returns>Done when the lights are off. The editors show the design at once.</returns>
    public Task EditDesign(DesignedEffect? design)
    {
        var stopped = Stop();
        SetDesign(design);
        return stopped;
    }

    private void SetDesign(DesignedEffect? design)
    {
        if (ReferenceEquals(design, EditedDesign)) return;
        if (design != null) _document.Quiet(() => design.Layers ??= []); // a design built in code without a list: never the scene's layers in its place
        _ctx.Design = design;
        Designer = design == null ? null : new DesignerViewModel(design, _show, (joins, change) => Operation(joins, () => Edit(change)), DesignChanged, _ctx.Palettes, DescriptionsChanged);
        EditedDesign = design;
        RebuildLayers();
        Library.Reload();
        Validate();
    }

    /// <param name="names">The parameters' names or types changed: the layer editors show their formulas (and what is wrong with them) again.</param>
    private void DesignChanged(bool names)
    {
        if (names)
        {
            _ctx.ForgetCatalogs(); // one new list of names for all the formula boxes, here and not while a formula is typed
            RebuildLayers();
        }
        else Library.Reload();
    }

    /// <summary>A parameter's label or description was set: the formula boxes show it in their lists.</summary>
    private void DescriptionsChanged()
    {
        _ctx.ForgetCatalogs();
        foreach (var layer in Layers) layer.UseCatalogs();
    }

    /// <summary>After undo or another show: the designer goes on with the design of the same id among the new objects,
    /// or closes if there is none.</summary>
    private void FollowDesign()
    {
        if (EditedDesign is not { } design) return;
        var now = FindDesign(design.Id);
        if (now == null) _ = Stop(); // not awaited: nothing plays at once, the lights follow
        SetDesign(now);
    }

    /// <summary>Adds a designed effect made of copies of <paramref name="layers"/>, named <paramref name="name"/> or the
    /// next free "name (2)". One undo step.</summary>
    /// <exception cref="ArgumentException">A layer is a group copy or a designed effect.</exception>
    public DesignedEffect CreateDesign(string name, IEnumerable<Layer> layers)
    {
        var design = DesignedEffect.FromLayers(_show.UniqueDesignName(name), layers);
        Operation(null, () => Edit(() => _show.Designs.Add(design)));
        return design;
    }

    private int DesignUses(DesignedEffect design) => _show.AllEffects().OfType<DesignedEffectInstance>().Count(u => u.DefinitionId == design.Id);

    /// <summary>The edited effect is in no clip or layer, so it can be deleted (the flyout's button is off otherwise).</summary>
    public bool IsDesignUnused => EditedDesign is { } design && DesignUses(design) == 0;

    /// <summary>Removes <see cref="EditedDesign"/> from the show and closes the designer; refused while clips or layers use it.</summary>
    [RelayCommand]
    private async Task RemoveDesign()
    {
        if (EditedDesign is not { } design || Used()) return;
        await Stop();
        if (EditedDesign != design || Used()) return; // closed, replaced by an undo or put to use meanwhile
        Operation(null, () => Edit(() => _show.Designs.Remove(design)));
        SetDesign(null);

        bool Used()
        {
            int uses = DesignUses(design);
            if (uses > 0) Status = $"'{design.Name}' is used by {uses} clip(s) or layer(s); remove those first.";
            return uses > 0;
        }
    }

    // ----- output -----

    /// <summary>Starts the output on the selected installation unless this screen already plays.</summary>
    /// <returns>False if it could not start; <see cref="Status"/> says why.</returns>
    private async Task<bool> EnsureStarted()
    {
        if (IsPlaying) return true;
        await _stopping; // a stop that is still switching the lights off comes first
        if (IsPlaying) return true; // another start got in meanwhile
        IsPlaying = _connecting = true;
        try
        {
            if (!OnLights && !In3D) throw new InvalidOperationException("Tick 'On the real lights' or '3D' to choose where to play.");
            if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first (create one on the Installations screen).");
            if (_loadedId != choice.Id) // picked while the last run played; otherwise it was read when it was picked
            {
                SetInstallation(_workspace.LoadInstallation(choice.Id));
                _loadedId = choice.Id;
            }
            var inst = _ctx.Installation!;
            Status = "Connecting…";
            await DropViewEngine(); // the one of the last run
            _active = _output;
            if (!OnLights)
            {
                // The same engine on stand-in devices: what the 3D view shows is rendered exactly as for the lights.
                _viewSession = new DeviceSession((_, address) =>
                {
                    var d = inst.Devices.First(d => d.Address == address);
                    return new VirtualDevice(d.Id, d.PixelCount, d.Format);
                }, _time);
                var view = _active = new OutputEngine(_viewSession, _time, _post);
                _unwatchView = Watch(view);
                Edit(() => _view = view);
            }
            await _active.StartAsync(inst, _show, Math.Clamp(Fps, 1, 60), owner: "the Show screen");
            if (!IsPlaying) // stopped or left while connecting
            {
                await _active.StopAsync();
                return false;
            }
            _settings.LastInstallationId = choice.Id;
            Status = _active.StatusText;
            return true;
        }
        catch (OperationCanceledException)
        {
            IsPlaying = false; // stopped while connecting: the stop says what there is to say
            Status = "Stopped.";
            return false;
        }
        catch (Exception e)
        {
            IsPlaying = false;
            Status = e.Message;
            return false;
        }
        finally
        {
            _connecting = false;
        }
    }

    /// <summary>Plays the selected scene, or the designed effect that is edited (with its parameters' defaults), until Stop.</summary>
    [RelayCommand]
    private async Task Play()
    {
        _listed = null; // Play ends the effect list's preview
        if (SelectedScene is not { } scene || !await EnsureStarted()) return;
        _playingScene = true;
        _looping = false; // Play shows the scene: a preview that was running ends
        _active.StopPreview();
        _active.Play(EditedDesign is { } design ? DesignScene(design) : (SelectedScene ?? scene).Scene);
    }

    /// <summary>Shows the selected layer (or group) alone, once or looping, in place of the scene if one plays.</summary>
    [RelayCommand]
    private async Task Preview()
    {
        if (EditedDesign == null && (PreviewGroup ? SelectedGroup == null : SelectedLayer == null))
        {
            Status = "Select a layer or a group to preview.";
            return;
        }
        _listed = null; // this preview takes the place of the effect list's
        if (await EnsureStarted()) StartPreview();
    }

    /// <summary>Plays an effect from the effect list alone, looping, where this screen plays (a modifier on a simple
    /// effect below it); null ends that: what played before plays on, or the lights go off if nothing did. Play,
    /// Preview and Stop end it too.</summary>
    public async Task PreviewEffect(EffectInfo? info)
    {
        if (info == null)
        {
            if (_listed == null) return;
            _listed = null;
            if (!_listedWasOn) await Stop();
            else if (_looping) StartPreview(); // the layer preview that was looping
            else StopPreview();
            return;
        }
        if (_listed == null) _listedWasOn = IsPlaying;
        _listed = info;
        if (!await EnsureStarted())
        {
            _listed = null;
            return;
        }
        // The one clicked last, if several were while connecting; none if the focus left meanwhile.
        if (_listed is { } now) _active.Preview(EffectDemoView.DemoScene(now), Math.Max(PreviewSeconds, 0.1), loop: true);
    }

    private void StartPreview()
    {
        _looping = Loop;
        // A layer of a designed effect needs the design's values: the whole design is shown, through a use with the defaults.
        if (EditedDesign is { } design) _active.Preview(DesignScene(design), Math.Max(PreviewSeconds, 0.1), Loop);
        else if (PreviewGroup && SelectedGroup is { } group) _active.Preview(group, Loop);
        else if (SelectedLayer is { } layer && SelectedScene is { } scene)
        {
            // A modifier changes what is below it, so it is previewed on top of the layers under it.
            var below = scene.Scene.Layers.OrderBy(l => l.Priority).TakeWhile(l => l != layer.Layer);
            _active.Preview(new Scene { Layers = layer.Layer.Content is Modifier ? [.. below, layer.Layer] : [layer.Layer] },
                Math.Max(PreviewSeconds, 0.1), Loop);
        }
    }

    /// <summary>Ends the preview: the scene plays on, or the lights go off if none was playing.</summary>
    [RelayCommand]
    private void StopPreview()
    {
        _looping = false;
        if (IsPlaying) _active.StopPreview();
    }

    /// <summary>Stops the output and switches the lights off. Does nothing while this screen is not playing, so
    /// leaving it never stops what another screen plays.</summary>
    [RelayCommand]
    private async Task Stop()
    {
        _listed = null;
        if (IsPlaying)
        {
            IsPlaying = _looping = _playingScene = false;
            _stopping = SwitchOff();
        }
        await _stopping; // also a stop begun earlier: done means the lights are off

        // Never faults: a stop that failed must not make every later start and stop fail with it.
        async Task SwitchOff()
        {
            try
            {
                var engine = _active;
                await engine.StopAsync();
                Status = engine.StatusText is { Length: > 0 } text ? text : "Stopped.";
            }
            catch (Exception e) { Status = e.Message; }
        }
    }
}
