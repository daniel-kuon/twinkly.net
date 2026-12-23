using System.Collections.ObjectModel;
using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Controls;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>What the Show screen edits: the timeline, one scene, or one designed effect (the effect designer).</summary>
public enum ShowMode { Timeline, Scene, Design }

/// <summary>The Show screen: the scene editor (<see cref="Effects"/>) and the timeline editor (<see cref="Timeline"/>)
/// on one page, with the music beside them. One of the two is the active part: it has the 3D view, the effect list
/// and the lights. The scene editor is also the effect designer: there it edits the layers of a designed effect in
/// place of a scene's. Switching parts stops what the other one lit before the new one is entered, so the two never
/// drive the lights at once. This class edits nothing itself: every change to the show goes through a command of a
/// part.</summary>
public sealed partial class ShowViewModel : PageViewModel, IInstallationPage
{
    private readonly OutputEngine? _output;
    private bool _isCurrent;     // the Show screen is the one showing
    private bool _enter;         // the screen was entered during a part switch: the part that shows is entered when that is done
    private int _switches;       // part switches that have not ended yet
    private PageViewModel? _heir; // the part a calibration left the running output to; if its start fails, nobody else stops it

    /// <param name="output">The live output both parts and the calibration play on.</param>
    public ShowViewModel(EffectTestViewModel effects, TimelineViewModel timeline, MusicViewModel? music = null, OutputEngine? output = null) : base("Show")
    {
        (Effects, Timeline, Music, _output) = (effects, timeline, music, output);
        Status = timeline.Status;
        JoinNotices();
        effects.PropertyChanged += (_, e) => PartChanged(effects, e.PropertyName);
        timeline.PropertyChanged += (_, e) => PartChanged(timeline, e.PropertyName);
        effects.DesignRequested += OpenDesign;
        timeline.DesignRequested += OpenDesign;
        void OpenDesign(string id)
        {
            if (Effects.FindDesign(id) is { } design) EditDesignCommand.Execute(design);
        }
    }

    public EffectTestViewModel Effects { get; }
    public TimelineViewModel Timeline { get; }
    public MusicViewModel? Music { get; }

    [ObservableProperty] public partial ShowMode Mode { get; private set; }
    public bool IsSceneMode => Mode == ShowMode.Scene;
    public bool IsTimelineMode => Mode == ShowMode.Timeline;
    /// <summary>The effect designer shows: the layers and parameters of <see cref="EffectTestViewModel.EditedDesign"/>.</summary>
    public bool IsDesignMode => Mode == ShowMode.Design;
    /// <summary>The scene editor is the active part: it edits a scene or a designed effect.</summary>
    public bool IsEffectsMode => Mode != ShowMode.Timeline;
    /// <summary>The part that was left is still switching its lights off: the screen is not usable meanwhile.</summary>
    [ObservableProperty] public partial bool IsSwitching { get; private set; }
    private bool IsReady => !IsSwitching;
    private bool CanStep => IsTimelineMode && !IsSwitching;

    partial void OnIsSwitchingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        PlayPauseCommand.NotifyCanExecuteChanged();
        NotifySteps();
    }

    private void NotifySteps()
    {
        GoToStartCommand.NotifyCanExecuteChanged();
        StepBackCommand.NotifyCanExecuteChanged();
        StepForwardCommand.NotifyCanExecuteChanged();
    }

    /// <summary>What a part said last, whichever it was.</summary>
    [ObservableProperty] public partial string Status { get; private set; }
    /// <summary>What the parts find wrong with the show, both of them; null if nothing.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }

    private PageViewModel Active => IsEffectsMode ? Effects : Timeline;

    private void PartChanged(PageViewModel part, string? name)
    {
        switch (name)
        {
            case nameof(Status):
                Status = part == Effects ? Effects.Status : Timeline.Status;
                break;
            case nameof(Notice):
                JoinNotices();
                break;
            case nameof(Positions) or nameof(Colors) or nameof(Handles) or nameof(Area) or nameof(MaskLines) or nameof(IsFlat) or nameof(DisplayUnit):
                if (part == Active) OnPropertyChanged(name);
                break;
            case nameof(Selected):
                if (part == Effects) OnPropertyChanged(name); // the part whose list the picker shows
                break;
            case nameof(IsPlaying):
                if (part == Effects) LightsChanged(Effects, Effects.IsPlaying, Effects.OnLights);
                OnPropertyChanged(nameof(IsPlaying));
                OnPropertyChanged(nameof(PlayGlyph));
                break;
            case nameof(TimelineViewModel.IsOutputOn):
                if (part == Timeline) LightsChanged(Timeline, Timeline.IsOutputOn, Timeline.OnLights);
                break;
            case nameof(OnLights) or nameof(In3D) or nameof(Fps) or nameof(CanUndo) or nameof(CanRedo):
                if (part == Timeline) OnPropertyChanged(name);
                break;
            case nameof(EffectTestViewModel.SelectedScene):
                if (part == Effects) OnPropertyChanged(nameof(EditedScene));
                break;
            case nameof(EffectTestViewModel.EditedDesign):
                // The design went away under the designer (removed, or an undo took it back): nothing is left to edit there.
                if (part == Effects && Effects.EditedDesign == null && IsDesignMode) _ = SwitchTo(ShowMode.Timeline);
                break;
        }
    }

    /// <summary>Neither part hides what the other found; a line both have shows once.</summary>
    private void JoinNotices()
    {
        string[] lines = [.. new[] { Effects.Notice, Timeline.Notice }.SelectMany(n => n?.Split('\n') ?? []).Distinct()];
        Notice = lines.Length == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>A part is about to play (Play, a preview, a click in the effect list): a calibration that runs ends
    /// first. One thing drives the lights. A part that plays on the real lights starts the engine the calibration
    /// runs on, so that is left running for it; if that start then fails, or the part plays in the 3D view only,
    /// the calibration's lights are switched off here.</summary>
    private void LightsChanged(PageViewModel part, bool on, bool onLights)
    {
        if (!on)
        {
            if (_heir != part) return;
            _heir = null;
            _ = _output?.StopAsync(); // the part's own if it did start: stopping twice does no harm
        }
        else if (Music is { Calibration.IsRunning: true } music)
        {
            if (onLights && _output != null)
            {
                music.Calibration.Abandon();
                _heir = part;
            }
            else _ = music.Calibration.StopAsync();
            Timeline.SetPlayhead(Timeline.Position); // the song goes back into the player, at its start
        }
    }

    partial void OnModeChanged(ShowMode value)
    {
        foreach (string name in (string[])
                 [
                     nameof(IsSceneMode), nameof(IsTimelineMode), nameof(IsDesignMode), nameof(IsEffectsMode), nameof(EditedScene), nameof(Library), nameof(Positions), nameof(Colors), nameof(Handles), nameof(Area), nameof(MaskLines),
                     nameof(IsFlat), nameof(DisplayUnit), nameof(MoveHandleCommand), nameof(IsPlaying), nameof(PlayGlyph),
                 ])
            OnPropertyChanged(name);
        NotifySteps();
    }

    // ----- the two parts -----

    /// <summary>The scene that is edited in place of the timeline; null while the timeline is. Setting one edits it.</summary>
    public SceneViewModel? EditedScene
    {
        get => IsSceneMode ? Effects.SelectedScene : null;
        set
        {
            if (value == null) return; // a list that is being read again lets go of its selection: that changes nothing
            Effects.SelectedScene = value;
            _ = SwitchTo(ShowMode.Scene);
        }
    }

    /// <summary>Back from a scene to the timeline.</summary>
    [RelayCommand]
    private Task EnterTimeline() => SwitchTo(ShowMode.Timeline);

    /// <summary>Makes the other part the active one. What the part that is left lit is off before the new one is
    /// entered (the order matters, as in <see cref="ShellViewModel"/>). Between a scene and the designer the part
    /// stays: it only stops what it lit. Any way out of the designer closes the design.</summary>
    private async Task SwitchTo(ShowMode mode)
    {
        if (Mode == mode) return;
        bool samePart = IsEffectsMode && mode != ShowMode.Timeline;
        PageViewModel left = mode == ShowMode.Timeline ? Effects : Timeline;
        Mode = mode;             // the view changes at once
        var closed = mode == ShowMode.Design ? Task.CompletedTask : Effects.EditDesign(null); // also stops what the designer lit
        if (samePart || !_isCurrent) // Entered() enters the active part later
        {
            await Task.WhenAll(closed, samePart ? Effects.LeaveAsync() : Task.CompletedTask);
            return;
        }
        IsSwitching = true;
        _switches++;
        try { await Task.WhenAll(left.LeaveAsync(), closed); }
        catch (Exception) { /* as the shell: a part that fails to stop must not keep the other from showing */ }
        finally { IsSwitching = --_switches > 0; } // an earlier or a later switch may still be stopping its part
        if (IsSwitching || !_isCurrent) return;  // the last switch to end enters
        try
        {
            if (_enter) Enter();                 // the screen was left and entered again meanwhile: all of it is entered
            else (IsEffectsMode ? (PageViewModel)Effects : Timeline).Entered(); // the part of the mode that won
        }
        catch (Exception e)
        {
            // Nobody awaits a switch: a part that fails to open says so here instead of leaving a half-loaded screen.
            Notice = NetText.OneLine($"'{Title}' could not be opened: {e.Message}", 120, "…");
        }
    }

    public override void Entered()
    {
        _isCurrent = true;
        if (IsSwitching) _enter = true; // the part that was left is still stopping: the switch that is under way enters
        else Enter();
    }

    private void Enter()
    {
        _enter = false;
        // Both parts work on the installation every screen shares; the active one also starts what it needs to show.
        if (IsEffectsMode)
        {
            Effects.Entered();
            Timeline.Refresh();
            Timeline.SyncShow();
        }
        else
        {
            Effects.Refresh(); // first: the top bar's picker shows its list and selection
            Timeline.Entered();
            Effects.SyncShow();
        }
    }

    /// <summary>Leaving the screen stops both parts and the calibration: the lights are off when the task is done.</summary>
    public override Task LeaveAsync()
    {
        _isCurrent = false;
        _enter = false;
        return Task.WhenAll(Effects.LeaveAsync(), Timeline.LeaveAsync(), Music?.Calibration.StopAsync() ?? Task.CompletedTask, StopOutput());
    }

    // ----- installation (the top bar) -----

    /// <summary>One list for the top bar's picker whichever part is active; both parts read the same installations.</summary>
    public ObservableCollection<InstallationChoice> Installations => Effects.Installations;

    /// <summary>The installation both parts work on (they take the shared one when the screen is entered); picking
    /// one gives it to both. Read from the scene part, whose list the picker shows.</summary>
    public InstallationChoice? Selected
    {
        get => Effects.Selected;
        set
        {
            // The picker lets go of its selection while the list is read again: that is no choice. A part with no
            // installation to show clears its own.
            if (value == null) return;
            Effects.Selected = value;
            Timeline.Selected = value;
        }
    }

    // ----- the 3D view and the effect list: the active part's -----

    public EffectLibraryViewModel Library => IsEffectsMode ? Effects.Library : Timeline.Library;
    public IReadOnlyList<Vector3>? Positions => IsEffectsMode ? Effects.Positions : Timeline.Positions;
    public IReadOnlyList<Rgb>? Colors => IsEffectsMode ? Effects.Colors : Timeline.Colors;
    public IReadOnlyList<ViewHandle>? Handles => IsEffectsMode ? Effects.Handles : Timeline.Handles;
    public IReadOnlyList<bool>? Area => IsEffectsMode ? Effects.Area : Timeline.Area;
    public IReadOnlyList<ViewLine>? MaskLines => IsEffectsMode ? Effects.MaskLines : Timeline.MaskLines;
    public bool IsFlat => IsEffectsMode ? Effects.IsFlat : Timeline.IsFlat;
    public CoordinateUnit DisplayUnit => Timeline.DisplayUnit;
    public IRelayCommand<HandleDrag> MoveHandleCommand => IsEffectsMode ? Effects.MoveHandleCommand : Timeline.MoveHandleCommand;

    // ----- where to play: one setting for both parts -----

    /// <summary>Play on the real lights. Applies from the next start.</summary>
    public bool OnLights
    {
        get => Timeline.OnLights;
        set => Effects.OnLights = Timeline.OnLights = value;
    }

    /// <summary>Show what plays in the 3D view.</summary>
    public bool In3D
    {
        get => Timeline.In3D;
        set => Effects.In3D = Timeline.In3D = value;
    }

    /// <summary>Frames per second rendered, and the length of a frame step; applies from the next start.</summary>
    public double Fps
    {
        get => Timeline.Fps;
        set => Effects.Fps = Timeline.Fps = value;
    }

    // ----- transport -----

    public bool IsPlaying => IsEffectsMode ? Effects.IsPlaying : Timeline.IsPlaying;
    public string PlayGlyph => IsPlaying ? "❚❚" : "▶";

    /// <summary>The timeline: plays from the playhead or pauses. A scene or a designed effect: plays it until the next press.</summary>
    [RelayCommand(CanExecute = nameof(IsReady))]
    private async Task PlayPause()
    {
        if (IsTimelineMode) await Timeline.PlayPauseCommand.ExecuteAsync(null);
        else if (Effects.IsPlaying) await Effects.StopCommand.ExecuteAsync(null);
        else await Effects.PlayCommand.ExecuteAsync(null);
    }

    /// <summary>Stops whatever this screen plays, the calibration too, and switches the lights off.</summary>
    [RelayCommand]
    private Task Stop() =>
        Task.WhenAll(Effects.StopCommand.ExecuteAsync(null), Timeline.StopCommand.ExecuteAsync(null), Music?.Calibration.StopAsync() ?? Task.CompletedTask, StopOutput());

    /// <summary>The live output off, whoever of this screen started it: while this screen shows, nothing else plays
    /// on it, so lights that a part or the calibration lost track of go off too.</summary>
    private Task StopOutput() => _output?.StopAsync() ?? Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanStep))]
    private void GoToStart() => Timeline.SeekCommand.Execute(0.0);

    [RelayCommand(CanExecute = nameof(CanStep))]
    private void StepBack() => Timeline.StepFrame(-1);

    [RelayCommand(CanExecute = nameof(CanStep))]
    private void StepForward() => Timeline.StepFrame(1);

    // ----- scenes -----

    /// <summary>Adds a scene and edits it.</summary>
    [RelayCommand]
    private void AddScene()
    {
        Effects.AddSceneCommand.Execute(null);
        EditedScene = Effects.SelectedScene;
    }

    /// <summary>Puts the scene that is edited onto the timeline at the playhead, and shows the timeline.</summary>
    [RelayCommand]
    private async Task PlaceScene()
    {
        if (Effects.SelectedScene is not { } selected) return;
        int at = Effects.Scenes.IndexOf(selected);
        await SwitchTo(ShowMode.Timeline);
        // Read again: an undo while the scene was still stopping brought new objects.
        if (at < 0 || at >= Effects.Scenes.Count) return;
        Timeline.SelectedScene = Effects.Scenes[at].Scene;
        Timeline.PlaceSceneCommand.Execute(null);
    }

    // ----- designed effects -----

    /// <summary>Opens <paramref name="design"/> in the effect designer. What plays stops; the designer lights nothing by itself.</summary>
    [RelayCommand]
    private Task EditDesign(DesignedEffect design)
    {
        if (IsSwitching || design == null) return Task.CompletedTask;
        var stopped = Effects.EditDesign(design); // first: the designer shows it as soon as the mode changes
        return Task.WhenAll(stopped, SwitchTo(ShowMode.Design));
    }

    /// <summary>Done: back from the designer to the timeline.</summary>
    [RelayCommand]
    private Task CloseDesign() => SwitchTo(ShowMode.Timeline);

    /// <summary>A new, empty designed effect, opened in the designer.</summary>
    [RelayCommand]
    private Task NewDesign() => CreateDesign("Effect", []);

    /// <summary>A designed effect from copies of the layers of the scene that is edited.</summary>
    [RelayCommand]
    private Task SaveSceneAsEffect() =>
        IsSceneMode && Effects.SelectedScene is { } scene ? CreateDesign(scene.Name, scene.Scene.Layers) : Task.CompletedTask;

    /// <summary>A designed effect of one layer: the preset that is selected in the effect list.</summary>
    [RelayCommand]
    private Task SavePresetAsEffect() =>
        Library.Selected is { IsPreset: true } preset ? CreateDesign(preset.Name, [new Layer { Content = preset.Info.Create() }]) : Task.CompletedTask;

    /// <summary>Opens the designed effect that is selected in the effect list.</summary>
    [RelayCommand]
    private Task EditSelectedDesign() =>
        Effects.FindDesign(Library.Selected?.DesignId) is { } design ? EditDesign(design) : Task.CompletedTask;

    private Task CreateDesign(string? name, IEnumerable<Layer> layers)
    {
        if (IsSwitching) return Task.CompletedTask;
        try
        {
            return EditDesign(Effects.CreateDesign(string.IsNullOrWhiteSpace(name) ? "Effect" : name.Trim(), layers));
        }
        catch (ArgumentException e)
        {
            Status = e.Message; // e.g. a scene with a group copy in it
            return Task.CompletedTask;
        }
    }

    // ----- undo: one history, the active part takes the step and the other reads the show again -----

    /// <summary>Not while a part is still stopping: the step would change the show under it.</summary>
    public bool CanUndo => Timeline.CanUndo && !IsSwitching;
    public bool CanRedo => Timeline.CanRedo && !IsSwitching;

    [RelayCommand]
    private void Undo() => Step(Effects.UndoCommand, Timeline.UndoCommand);

    [RelayCommand]
    private void Redo() => Step(Effects.RedoCommand, Timeline.RedoCommand);

    private void Step(IRelayCommand ofScene, IRelayCommand ofTimeline)
    {
        if (IsSwitching) return; // also by Ctrl+Z
        if (IsEffectsMode)
        {
            ofScene.Execute(null);
            Timeline.SyncShow(); // what came back are new objects: no edit may land on the ones it still showed
        }
        else
        {
            ofTimeline.Execute(null);
            Effects.SyncShow();
        }
    }

    // ----- music -----

    /// <summary>Starts the latency calibration on the selected installation, after stopping what plays; or stops it.</summary>
    [RelayCommand]
    private async Task ToggleCalibration()
    {
        if (Music is not { } music) return;
        if (!music.Calibration.IsRunning) await Task.WhenAll(Effects.StopCommand.ExecuteAsync(null), Timeline.StopCommand.ExecuteAsync(null));
        await music.ToggleCalibrationCommand.ExecuteAsync(Selected?.Id);
    }

    // ----- narrow window: the side panels open over the middle, one at a time -----

    [ObservableProperty] public partial bool LeftOpen { get; set; }
    [ObservableProperty] public partial bool RightOpen { get; set; }

    partial void OnLeftOpenChanged(bool value)
    {
        if (value) RightOpen = false;
    }

    partial void OnRightOpenChanged(bool value)
    {
        if (value) LeftOpen = false;
    }
}
