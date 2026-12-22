using System.Collections.ObjectModel;
using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Controls;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>What the Show screen edits: the timeline, or one scene.</summary>
public enum ShowMode { Timeline, Scene }

/// <summary>The Show screen: the scene editor (<see cref="Effects"/>) and the timeline editor (<see cref="Timeline"/>)
/// on one page, with the music beside them. One of the two is the active part: it has the 3D view, the effect list
/// and the lights. Switching parts stops what the other one lit before the new one is entered, so the two never
/// drive the lights at once. This class edits nothing itself: every change to the show goes through a command of a
/// part.</summary>
public sealed partial class ShowViewModel : PageViewModel, IInstallationPage
{
    private bool _isCurrent; // the Show screen is the one showing

    public ShowViewModel(EffectTestViewModel effects, TimelineViewModel timeline, MusicViewModel? music = null) : base("Show")
    {
        (Effects, Timeline, Music) = (effects, timeline, music);
        Status = timeline.Status;
        Notice = effects.Notice ?? timeline.Notice;
        effects.PropertyChanged += (_, e) => PartChanged(effects, e.PropertyName);
        timeline.PropertyChanged += (_, e) => PartChanged(timeline, e.PropertyName);
    }

    public EffectTestViewModel Effects { get; }
    public TimelineViewModel Timeline { get; }
    public MusicViewModel? Music { get; }

    [ObservableProperty] public partial ShowMode Mode { get; private set; }
    public bool IsSceneMode => Mode == ShowMode.Scene;
    public bool IsTimelineMode => Mode == ShowMode.Timeline;
    /// <summary>The part that was left is still switching its lights off: the screen is not usable meanwhile.</summary>
    [ObservableProperty] public partial bool IsSwitching { get; private set; }

    /// <summary>What a part said last, whichever it was.</summary>
    [ObservableProperty] public partial string Status { get; private set; }
    /// <summary>What a part found wrong with the show last; null if nothing.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }

    private PageViewModel Active => IsSceneMode ? Effects : Timeline;

    private void PartChanged(PageViewModel part, string? name)
    {
        switch (name)
        {
            case nameof(Status):
                Status = part == Effects ? Effects.Status : Timeline.Status;
                break;
            case nameof(Notice):
                Notice = part == Effects ? Effects.Notice : Timeline.Notice;
                break;
            case nameof(Positions) or nameof(Colors) or nameof(Handles) or nameof(IsFlat) or nameof(DisplayUnit) or nameof(Selected):
                if (part == Active) OnPropertyChanged(name);
                break;
            case nameof(IsPlaying):
                OnPropertyChanged(nameof(IsPlaying));
                OnPropertyChanged(nameof(PlayGlyph));
                break;
            case nameof(OnLights) or nameof(In3D) or nameof(Fps) or nameof(CanUndo) or nameof(CanRedo):
                if (part == Timeline) OnPropertyChanged(name);
                break;
            case nameof(EffectTestViewModel.SelectedScene):
                if (part == Effects) OnPropertyChanged(nameof(EditedScene));
                break;
        }
    }

    partial void OnModeChanged(ShowMode value)
    {
        foreach (string name in (string[])
                 [
                     nameof(IsSceneMode), nameof(IsTimelineMode), nameof(EditedScene), nameof(Library), nameof(Positions), nameof(Colors), nameof(Handles),
                     nameof(IsFlat), nameof(DisplayUnit), nameof(MoveHandleCommand), nameof(IsPlaying), nameof(PlayGlyph), nameof(Selected),
                 ])
            OnPropertyChanged(name);
        GoToStartCommand.NotifyCanExecuteChanged();
        StepBackCommand.NotifyCanExecuteChanged();
        StepForwardCommand.NotifyCanExecuteChanged();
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
    /// entered (the order matters, as in <see cref="ShellViewModel"/>).</summary>
    private async Task SwitchTo(ShowMode mode)
    {
        if (Mode == mode) return;
        PageViewModel left = mode == ShowMode.Scene ? Timeline : Effects, entered = mode == ShowMode.Scene ? Effects : Timeline;
        Mode = mode;             // the view changes at once
        if (!_isCurrent) return; // Entered() enters the active part later
        IsSwitching = true;
        try { await left.LeaveAsync(); }
        catch (Exception) { /* as the shell: a part that fails to stop must not keep the other from showing */ }
        finally { IsSwitching = false; }
        if (Mode == mode && _isCurrent) entered.Entered(); // a later switch wins
    }

    public override void Entered()
    {
        _isCurrent = true;
        // Both parts work on the installation every screen shares; the active one also starts what it needs to show.
        if (IsSceneMode)
        {
            Effects.Entered();
            Timeline.Refresh();
            Timeline.SyncShow();
        }
        else
        {
            Timeline.Entered();
            Effects.Refresh();
            Effects.SyncShow();
        }
    }

    /// <summary>Leaving the screen stops both parts and the calibration: the lights are off when the task is done.</summary>
    public override Task LeaveAsync()
    {
        _isCurrent = false;
        return Task.WhenAll(Effects.LeaveAsync(), Timeline.LeaveAsync(), Music?.Calibration.StopAsync() ?? Task.CompletedTask);
    }

    // ----- installation (the top bar) -----

    /// <summary>One list for the top bar's picker whichever part is active; both parts read the same installations.</summary>
    public ObservableCollection<InstallationChoice> Installations => Effects.Installations;

    /// <summary>The active part's installation; picking one gives it to both parts.</summary>
    public InstallationChoice? Selected
    {
        get => IsSceneMode ? Effects.Selected : Timeline.Selected;
        set
        {
            Effects.Selected = value;
            Timeline.Selected = value;
        }
    }

    // ----- the 3D view and the effect list: the active part's -----

    public EffectLibraryViewModel Library => IsSceneMode ? Effects.Library : Timeline.Library;
    public IReadOnlyList<Vector3>? Positions => IsSceneMode ? Effects.Positions : Timeline.Positions;
    public IReadOnlyList<Rgb>? Colors => IsSceneMode ? Effects.Colors : Timeline.Colors;
    public IReadOnlyList<ViewHandle>? Handles => IsSceneMode ? Effects.Handles : Timeline.Handles;
    public bool IsFlat => IsSceneMode ? Effects.IsFlat : Timeline.IsFlat;
    public CoordinateUnit DisplayUnit => Timeline.DisplayUnit;
    public IRelayCommand<HandleDrag> MoveHandleCommand => IsSceneMode ? Effects.MoveHandleCommand : Timeline.MoveHandleCommand;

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

    public bool IsPlaying => IsSceneMode ? Effects.IsPlaying : Timeline.IsPlaying;
    public string PlayGlyph => IsPlaying ? "❚❚" : "▶";

    /// <summary>The timeline: plays from the playhead or pauses. A scene: plays it until the next press.</summary>
    [RelayCommand]
    private async Task PlayPause()
    {
        if (Music is { Calibration.IsRunning: true } music)
        {
            await music.Calibration.StopAsync(); // one thing drives the lights
            Timeline.SeekCommand.Execute(Timeline.Position); // the song is back in the player, at its start
        }
        if (IsTimelineMode) await Timeline.PlayPauseCommand.ExecuteAsync(null);
        else if (Effects.IsPlaying) await Effects.StopCommand.ExecuteAsync(null);
        else await Effects.PlayCommand.ExecuteAsync(null);
    }

    /// <summary>Stops whatever plays and switches the lights off.</summary>
    [RelayCommand]
    private Task Stop() => Task.WhenAll(Effects.StopCommand.ExecuteAsync(null), Timeline.StopCommand.ExecuteAsync(null));

    [RelayCommand(CanExecute = nameof(IsTimelineMode))]
    private void GoToStart() => Timeline.SeekCommand.Execute(0.0);

    [RelayCommand(CanExecute = nameof(IsTimelineMode))]
    private void StepBack() => Timeline.StepFrame(-1);

    [RelayCommand(CanExecute = nameof(IsTimelineMode))]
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
        if (Effects.SelectedScene is not { } scene) return;
        await SwitchTo(ShowMode.Timeline);
        Timeline.SelectedScene = scene.Scene;
        Timeline.PlaceSceneCommand.Execute(null);
    }

    // ----- undo: one history, the active part takes the step and the other reads the show again -----

    public bool CanUndo => Timeline.CanUndo;
    public bool CanRedo => Timeline.CanRedo;

    [RelayCommand]
    private void Undo() => Step(Effects.UndoCommand, Timeline.UndoCommand);

    [RelayCommand]
    private void Redo() => Step(Effects.RedoCommand, Timeline.RedoCommand);

    private void Step(IRelayCommand ofScene, IRelayCommand ofTimeline)
    {
        if (IsSceneMode)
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
        if (!music.Calibration.IsRunning) await Stop();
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
