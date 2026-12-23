using System.Collections.ObjectModel;
using System.Numerics;
using System.Security.Cryptography;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>The clock a timeline follows while no music plays: runs, pauses and jumps like a player.</summary>
public sealed class TimelineClock(TimeProvider time) : IPlaybackClock
{
    private readonly Lock _gate = new();
    private long _started;
    private double _origin;
    private bool _running;

    public double PositionSeconds
    {
        get { lock (_gate) return _running ? _origin + time.GetElapsedTime(_started).TotalSeconds : _origin; }
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_running) return;
            _started = time.GetTimestamp();
            _running = true;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _origin = PositionSeconds;
            _running = false;
        }
    }

    public void Seek(double seconds)
    {
        lock (_gate)
        {
            _origin = seconds;
            _started = time.GetTimestamp();
        }
    }
}

public sealed partial class TrackViewModel(Track track, Action<Action> edit) : ObservableObject
{
    public Track Track => track;
    [ObservableProperty] public partial string Name { get; set; } = track.Name;
    partial void OnNameChanged(string value) => edit(() => track.Name = value ?? "");
}

public sealed partial class GroupViewModel(GroupDefinition definition, Action<Action> edit) : ObservableObject
{
    public GroupDefinition Definition => definition;
    [ObservableProperty] public partial string Name { get; set; } = definition.Name;
    partial void OnNameChanged(string value) => edit(() => definition.Name = value ?? "");
}

/// <summary>One clip as the timeline shows it. Setting a number changes the clip at once.</summary>
public sealed partial class ClipViewModel : ObservableObject
{
    private readonly Action<ClipViewModel> _store;
    private bool _quiet;

    public ClipViewModel(Clip clip, int trackIndex, string title, Action<ClipViewModel> store)
    {
        (Clip, _store) = (clip, store);
        Load(trackIndex, title);
    }

    /// <summary>Reads the numbers again from the clip, e.g. after it went into a group.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(Title))]
    internal void Load(int trackIndex, string title)
    {
        bool was = _quiet;
        _quiet = true;
        (TrackIndex, Title) = (trackIndex, title);
        (Start, Duration, FadeIn, FadeOut) = (Clip.Start, Clip.Duration, Clip.FadeIn, Clip.FadeOut);
        _quiet = was;
    }

    public Clip Clip { get; }
    public string Title { get; private set; }
    public bool IsGroupCopy => Clip.Content is GroupInstanceEffect;
    /// <summary>Which track (row) the clip is on.</summary>
    public int TrackIndex { get; internal set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    /// <summary>Seconds from the start of the timeline.</summary>
    [ObservableProperty] public partial double Start { get; set; }
    [ObservableProperty] public partial double Duration { get; set; }
    [ObservableProperty] public partial double FadeIn { get; set; }
    [ObservableProperty] public partial double FadeOut { get; set; }
    public double End => Start + Duration;

    partial void OnStartChanged(double value) => Store();
    partial void OnDurationChanged(double value) => Store();
    partial void OnFadeInChanged(double value) => Store();
    partial void OnFadeOutChanged(double value) => Store();

    /// <summary>Start and length in one step, so no frame sees one without the other.</summary>
    public void Place(double start, double duration)
    {
        _quiet = true;
        (Start, Duration) = (start, duration);
        _quiet = false;
        Store();
    }

    private void Store()
    {
        if (!_quiet) _store(this);
    }
}

/// <summary>One adjustable parameter of a group, on one copy: ticked, the copy has its own value (constant, keyframes
/// or music) in place of the group's.</summary>
public sealed partial class OverrideViewModel : ObservableObject
{
    private readonly GroupInstanceEffect _copy;
    private readonly Func<ParamValue> _groupValue;
    private readonly double _seconds; // how long the clip inside the group lasts
    private readonly Action<Action> _edit;
    private readonly bool _loading = true;

    /// <param name="show">The show of the group: a use of a designed effect without a value of its own plays its design's default.</param>
    public OverrideViewModel(ExposedParam exposed, GroupInstanceEffect copy, GroupDefinition definition, Action<Action> edit, Show show)
    {
        (Name, _copy, _edit) = (exposed.Name, copy, edit);
        var inner = definition.Content.Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == exposed.ClipId);
        _seconds = inner?.Duration ?? definition.Length;
        _groupValue = () =>
        {
            var content = inner?.Content;
            if (content?.Params.GetValueOrDefault(exposed.ParamName) is { } set) return set;
            var defined = content is DesignedEffectInstance use
                ? show.Designs?.Find(d => d?.Id == use.DefinitionId)?.Params?.Find(p => p?.Name == exposed.ParamName && p.Type == DesignParamType.Number)
                : null;
            return new ConstantParam(defined?.Default ?? 0);
        };
        if (copy.Overrides.TryGetValue(Name, out var value))
        {
            IsOverridden = true;
            Param = Editor(value);
        }
        _loading = false;
    }

    public string Name { get; }
    [ObservableProperty] public partial bool IsOverridden { get; set; }
    /// <summary>The copy's own value; null while it plays the group's.</summary>
    [ObservableProperty] public partial ParamViewModel? Param { get; private set; }

    partial void OnIsOverriddenChanged(bool value)
    {
        if (_loading) return;
        if (value)
        {
            var start = _groupValue(); // begin with what the group has now
            _edit(() => _copy.Overrides[Name] = start);
            Param = Editor(start);
        }
        else
        {
            _edit(() => _copy.Overrides.Remove(Name));
            Param = null;
        }
    }

    // ponytail: numbers are shown as stored; a sphere's coordinates on a copy are not converted to the display unit.
    private ParamViewModel Editor(ParamValue value) => new(Name, value, v => _edit(() => _copy.Overrides[Name] = v), clipSeconds: _seconds) { Span = _seconds };
}

/// <summary>The timeline editor: tracks and clips of a show's timeline against its music (waveform, beats, snapping),
/// and the show's groups — made from selected clips, edited in this same editor as a small timeline of their own, and
/// placed as copies that all follow the group, each with its own values for the parameters the group exposes.
/// Plays on an installation's real lights and/or in the 3D view through the <see cref="OutputEngine"/>, in step with
/// the music if the timeline has one and by a clock of its own otherwise. No error leaves this class; they end up
/// in <see cref="Status"/>.</summary>
public sealed partial class TimelineViewModel : PageViewModel
{
    public const double MinClipSeconds = 0.05;
    private static readonly Dictionary<Type, string> EffectNames = EffectRegistry.All.ToDictionary(i => i.Create().GetType(), i => i.DisplayName);

    /// <summary>Stands in for a clip's effect while a track without a selected clip is edited.</summary>
    private sealed class TrackSettings : Effect
    {
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) { }
    }

    private sealed class EngineClock(TimelineViewModel owner) : IPlaybackClock
    {
        public double PositionSeconds => owner.EngineTime;
    }

    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly OutputEngine _output;
    private readonly MusicViewModel? _music;
    private readonly IAudioPlayer? _player;
    private readonly IFilePicker? _picker;
    private readonly TimeProvider? _time;
    private readonly Action<Action>? _post;
    private readonly EditorContext _ctx;
    private readonly ShowDocument _document;
    private readonly TimelineClock _clock;
    private readonly EngineClock _engineClock;
    private OutputEngine? _view;   // plays for the 3D view only, on virtual devices
    private OutputEngine _active;  // the engine this screen played on last
    private Show _show = new();
    private Layer? _proxy;         // what Editor edits: the selected clip's effect with its track's blending and masks
    private Track? _proxyTrack;
    private GroupInstanceEffect? _copy;
    private DispatcherTimer? _timer;
    private bool _connecting, _selecting, _loadingCopy;
    private Task _stopping = Task.CompletedTask;
    private Action? _unwatchView;  // takes this screen's handlers off _view
    private DeviceSession? _viewSession; // _view's stand-in devices
    private bool _restoring;
    private bool _away;            // another screen is showing
    private EffectInfo? _listed;   // the effect list's preview that plays (or is about to)
    private bool _listedWasOn;     // the output was on when that began
    private Task<bool> _starting = Task.FromResult(false); // the last start of the output, which may still be connecting
    private bool _startFailed;     // the lights did not answer: only Play tries them again
    private int _stops;            // counts the stops: a start that was waiting when one came does not start any more
    private string? _loadedId;     // the installation the view and the editor show
    private bool _building;        // the editor is being built: what it sets is no edit by the user
    private bool _drawing;         // a drawing of the playhead's frame is on its way
    private LedGeometry? _leds;    // the LEDs it is drawn for

    /// <param name="music">Reads and analyses music files (and loads them into <paramref name="player"/>); without it
    /// timelines play without sound.</param>
    /// <param name="time">Clock and <paramref name="post"/> (see <see cref="OutputEngine"/>) for the 3D view and the
    /// playhead; tests pass their own.</param>
    /// <param name="document">The open show, shared with the scene editor; null gives this one one of its own.</param>
    public TimelineViewModel(Workspace workspace, AppSettings settings, OutputEngine output, MusicViewModel? music = null,
        IAudioPlayer? player = null, IFilePicker? picker = null, TimeProvider? time = null, Action<Action>? post = null,
        ShowDocument? document = null) : base("Timeline")
    {
        _document = document ?? new ShowDocument(workspace);
        (_workspace, _settings, _output, _music, _player, _picker, _time, _post) = (workspace, settings, output, music, player, picker, time, post);
        _active = output;
        _clock = new TimelineClock(time ?? TimeProvider.System);
        _engineClock = new EngineClock(this);
        _ctx = new EditorContext(settings, change =>
        {
            Operation(_proxy, () => Edit(() =>
            {
                change();
                if (_proxy is { } p && _proxyTrack is { } t) (t.Blend, t.Opacity, t.Priority, t.Mask, t.WhiteLight) = (p.Blend, p.Opacity, p.Priority, p.Mask, p.WhiteLight);
            }));
            Changed?.Invoke();
            if (!_building) ShowOnLights();
        }) { HasLength = true, ParamsChanged = ListExposable, EditDesign = id => DesignRequested?.Invoke(id) };
        Changed += UpdateHandles;
        Changed += ShowPlayhead;
        _document.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CanUndo) or nameof(CanRedo)) OnPropertyChanged(e.PropertyName);
        };
        Watch(output);
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AppSettings.DisplayUnit)) return;
            OnPropertyChanged(nameof(DisplayUnit));
            BuildEditor();
        };
        Library = new EffectLibraryViewModel(info => SelectedEffect = info, info =>
        {
            SelectedEffect = info;
            AddClip();
        }, workspace.Presets, () => SelectedClip?.Clip.Content, info => _ = PreviewEffect(info), () => _show.Designs, () => _show);
        Library.Seconds = () => _ctx.ClipSeconds;
        SelectedEffect = Effects.FirstOrDefault(e => e.TypeName == "chase") ?? Effects[0];
        _document.Changed += () =>
        {
            _ = Stop(); // what played was of the show before; not awaited: IsOutputOn is off at once, the lights follow
            SetShow();
        };
        SetShow();
        Refresh();
    }

    /// <summary>Something that is drawn changed (clips, tracks, selection): the lanes paint again.</summary>
    public event Action? Changed;
    /// <summary>"Edit effect…" on a clip: the designed effect of that id is to be opened in the designer.</summary>
    public event Action<string>? DesignRequested;

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }
    /// <summary>The name the show is saved under.</summary>
    [ObservableProperty] public partial string ShowName { get; set; } = "";
    /// <summary>What the show refers to that is not there (groups, adjustable parameters); null if all is.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Add clips, then press Play.";

    public ObservableCollection<Timeline> Timelines { get; } = [];
    [ObservableProperty] public partial Timeline? SelectedTimeline { get; set; }
    /// <summary>The group whose content is being edited in place of the timeline; null while the timeline is.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEditingGroup), nameof(EditingTitle), nameof(Music), nameof(HasMusic)),
     NotifyCanExecuteChangedFor(nameof(AddMusicTracksCommand))]
    public partial GroupDefinition? EditingGroup { get; private set; }
    public bool IsEditingGroup => EditingGroup != null;
    public string EditingTitle => EditingGroup is { } g ? $"Editing clip group '{g.Name}': every copy follows." : "";
    /// <summary>What the lanes show and Play plays: the selected timeline, or the content of <see cref="EditingGroup"/>.</summary>
    public Timeline? Current => EditingGroup?.Content ?? SelectedTimeline;

    /// <summary>Seconds; of the group while one is edited. Grows by itself when a clip is put beyond the end.</summary>
    public double Length
    {
        get => EditingGroup?.Length ?? SelectedTimeline?.Length ?? 0;
        set => Operation("length", () => SetLength(value));
    }

    private void SetLength(double value)
    {
        if (Current is not { } current || !double.IsFinite(value)) return;
        double length = Math.Max(value, 0.1);
        Edit(() =>
        {
            current.Length = length;
            if (EditingGroup is { } group) group.Length = length;
        });
        OnPropertyChanged(nameof(Length));
        OnPropertyChanged(nameof(TimeText));
        Changed?.Invoke();
    }

    public ObservableCollection<TrackViewModel> Tracks { get; } = [];
    [ObservableProperty] public partial TrackViewModel? SelectedTrack { get; set; }
    public ObservableCollection<ClipViewModel> Clips { get; } = [];
    /// <summary>The clip whose numbers and effect are shown; several may be selected (<see cref="ClipViewModel.IsSelected"/>).</summary>
    [ObservableProperty] public partial ClipViewModel? SelectedClip { get; private set; }
    /// <summary>The selected clip's effect (parameters with their keyframes) and its track's blending and masks.</summary>
    [ObservableProperty] public partial LayerViewModel? Editor { get; private set; }

    /// <summary>The effect <see cref="AddClipCommand"/> places.</summary>
    public IReadOnlyList<EffectInfo> Effects => EffectRegistry.All;
    [ObservableProperty] public partial EffectInfo SelectedEffect { get; set; }
    partial void OnSelectedEffectChanged(EffectInfo value) => Library.Show(value);
    /// <summary>The effect list: picking sets <see cref="SelectedEffect"/>, a double click adds a clip of it, and its
    /// entries are dragged onto the lanes (<see cref="DropEffect"/>).</summary>
    public EffectLibraryViewModel Library { get; }

    /// <summary>Clip starts and ends go to the nearest beat of the music (or the very start). Without music nothing snaps.</summary>
    [ObservableProperty] public partial bool SnapToBeats { get; set; } = true;
    /// <summary>Pixels per second in the lanes.</summary>
    [ObservableProperty] public partial double Zoom { get; set; } = 60;
    /// <summary>The timeline's music; null without music and while a group is edited.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Music), nameof(HasMusic)), NotifyCanExecuteChangedFor(nameof(AddMusicTracksCommand))]
    public partial MusicAnalysis? Analysis { get; private set; }
    /// <summary>The music whose waveform and beats belong to what the lanes show; a group has none.</summary>
    public MusicAnalysis? Music => EditingGroup == null ? Analysis : null;
    public bool HasMusic => Music != null;
    /// <summary>The music model (volume, meters); null where no music plays.</summary>
    public MusicViewModel? MusicPlayer => _music;
    public string MusicName => SelectedTimeline?.MusicPath is { } path ? Path.GetFileName(path) : "No music";

    /// <summary>The playhead, in seconds.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TimeText), nameof(FrameNumber), nameof(FrameText))]
    public partial double Position { get; private set; }
    public string TimeText => $"{Clock(Position)} / {Clock(Length)}";

    /// <summary>Minutes, seconds and hundredths (<c>m:ss.ff</c>), always with a point: a time code, not an entered number.</summary>
    public static string Clock(double seconds)
    {
        long hundredths = double.IsFinite(seconds) ? (long)Math.Round(Math.Max(seconds, 0) * 100) : 0;
        return $"{hundredths / 6000}:{hundredths / 100 % 60:00}.{hundredths % 100:00}"; // whole numbers: the same in every culture
    }

    /// <summary>How long one frame of <see cref="Fps"/> lasts, in seconds.</summary>
    public double FrameSeconds => 1 / Math.Clamp(double.IsFinite(Fps) ? Fps : 15, 1, 60);
    /// <summary>The frame the playhead is in, counted from 0.</summary>
    public int FrameNumber => (int)Math.Floor(Position / FrameSeconds + 1e-6);
    public string FrameText => $"frame {FrameNumber}";
    /// <summary>The playhead is moving.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlayText))] public partial bool IsPlaying { get; private set; }
    public string PlayText => IsPlaying ? "Pause" : "Play";
    /// <summary>The engine renders the playhead's frame (to the lights and/or the 3D view), also while paused. While it
    /// is off this screen draws that frame for the 3D view itself.</summary>
    [ObservableProperty] public partial bool IsOutputOn { get; private set; }
    partial void OnIsOutputOnChanged(bool value) => ShowPlayhead();
    /// <summary>Play on the real lights. Applies from the next start.</summary>
    [ObservableProperty] public partial bool OnLights { get; set; } = true;
    /// <summary>Show what plays in the 3D view. With <see cref="OnLights"/> off nothing is sent to the lights.</summary>
    [ObservableProperty] public partial bool In3D { get; set; } = true;
    partial void OnIn3DChanged(bool value) => ShowPlayhead();
    partial void OnOnLightsChanged(bool value) => _startFailed = false;
    /// <summary>Frames per second rendered; applies from the next start.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FrameSeconds), nameof(FrameNumber), nameof(FrameText))]
    public partial double Fps { get; set; } = 15;
    [ObservableProperty] public partial IReadOnlyList<Vector3>? Positions { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<Rgb>? Colors { get; private set; }
    public CoordinateUnit DisplayUnit => _settings.DisplayUnit;
    /// <summary>The installation is a wall: the view shows it straight on.</summary>
    public bool IsFlat => _ctx.Installation?.Mode == ScanMode.Wall2D;
    /// <summary>The places of the selected clip's effect to drag in the view (<see cref="PositionHandles"/>), where they
    /// are at the playhead.</summary>
    [ObservableProperty] public partial IReadOnlyList<LightShow.App.Controls.ViewHandle>? Handles { get; private set; }
    /// <summary>The LEDs the selected clip (without one: the selected track) can reach at the playhead
    /// (<see cref="PositionHandles.Area"/>); null for all.</summary>
    [ObservableProperty] public partial IReadOnlyList<bool>? Area { get; private set; }
    /// <summary>The shapes of the selected track's masks (<see cref="PositionHandles.MaskLines"/>).</summary>
    [ObservableProperty] public partial IReadOnlyList<LightShow.App.Controls.ViewLine>? MaskLines { get; private set; }

    private double _handleTime; // the clip time a handle drag started at: the whole drag sets that moment

    /// <summary>The playhead, in seconds since the selected clip started (kept inside the clip).</summary>
    private double ClipTime => SelectedClip is { Clip: var clip } ? Math.Clamp(Position - clip.Start, 0, clip.Duration) : 0;

    private void UpdateHandles()
    {
        var now = PositionHandles.Of(Editor, _ctx.Geometry, ClipTime); // none for a track without a selected clip
        // The playhead moves many times a second: the view is told only when something moved.
        if (now == null ? Handles != null : Handles == null || !now.SequenceEqual(Handles)) Handles = now;
        var area = PositionHandles.Area(Editor, _ctx.Geometry, now);
        if (area == null ? Area != null : Area == null || !area.SequenceEqual(Area)) Area = area;
        var lines = PositionHandles.MaskLines(Editor, _ctx.Geometry, IsFlat);
        if (lines == null ? MaskLines != null : MaskLines == null || !lines.SequenceEqual(MaskLines)) MaskLines = lines;
    }

    partial void OnPositionChanged(double value)
    {
        UpdateHandles();
        if (!IsPlaying) ShowPlayhead(); // playing, the engine follows by its clock
    }

    /// <summary>What the playhead shows may have changed: the engine renders it anew while paused (its modifiers
    /// then remember what was before the playhead, however it got there), or it is drawn here while no engine renders.</summary>
    private void ShowPlayhead()
    {
        if (!IsOutputOn || _connecting) DrawPlayhead();
        else if (!IsPlaying && Current is { } current) _active.Play(current, _engineClock, UsesAudio ? Analysis : null);
    }

    /// <summary>Draws the playhead's frame for the 3D view, without an engine and without the lights.</summary>
    // ponytail: on the UI thread, once per change; a long trail replays its memory each time. On a thread of its own if dragging ever stutters.
    private void DrawPlayhead()
    {
        if (_drawing || _away || !In3D) return;
        _drawing = true; // several changes in a row are one drawing
        (_post ?? (a => Dispatcher.UIThread.Post(a)))(() =>
        {
            _drawing = false;
            if (_away || IsOutputOn && !_connecting) return;
            if (Current is not { } current || _leds is not { } geometry)
            {
                Colors = null;
                return;
            }
            var music = UsesAudio ? Analysis : null;
            var frame = new Rgb[geometry.Count];
            try
            {
                Edit(() => new ShowRenderer(_show, geometry) { MusicAt = music == null ? null : music.At }
                    .RenderTimeline(current, Position, music?.At(Position) ?? MusicFrame.Silent, frame));
                Colors = frame;
            }
            catch (Exception e) { Status = e.Message; }
        });
    }
    partial void OnEditorChanged(LayerViewModel? value) => UpdateHandles();

    /// <summary>A handle was dragged in the view: its position parameters follow, at the playhead. A drag is one undo step.</summary>
    [RelayCommand]
    private void MoveHandle(LightShow.App.Controls.HandleDrag drag)
    {
        if (SelectedClip == null || Editor is not { } layer || _ctx.Geometry is not { } geometry) return;
        if (drag.Start)
        {
            _document.EndStep(); // a step of its own, not one with the slider moved before
            if (IsPlaying) Pause(); // else the ring follows the playhead away from the pointer
            _handleTime = ClipTime;
        }
        if (!PositionHandles.Move(layer, geometry, drag.Index, drag.Position, _handleTime, IsFlat) && drag.Start) Status = PositionHandles.Refused; // once per drag
        if (drag.End) _document.EndStep();
        ShowOnLights();
    }

    public ObservableCollection<GroupViewModel> Groups { get; } = [];
    [ObservableProperty] public partial GroupViewModel? SelectedGroup { get; set; }

    // ----- the selected clip, if it is a group copy -----
    [ObservableProperty] public partial bool IsCopySelected { get; private set; }
    [ObservableProperty] public partial string CopyGroupName { get; private set; } = "";
    public IReadOnlyList<GroupTimeMode> TimeModes => Enum.GetValues<GroupTimeMode>();
    /// <summary>What the copy does when it is longer or shorter than its group.</summary>
    [ObservableProperty] public partial GroupTimeMode CopyTimeMode { get; set; }
    public ObservableCollection<OverrideViewModel> Overrides { get; } = [];
    /// <summary>Says which values the copy carries for parameters its group does not expose (they do nothing); null if none.</summary>
    [ObservableProperty] public partial string? UnknownOverrides { get; private set; }

    // ----- the group being edited -----
    /// <summary>The parameters of the edited group that its copies may set for themselves.</summary>
    public ObservableCollection<ExposedParam> Exposed { get; } = [];
    /// <summary>The selected clip's parameters, for <see cref="ExposeCommand"/>.</summary>
    [ObservableProperty] public partial IReadOnlyList<string> ExposableParams { get; private set; } = [];
    [ObservableProperty] public partial string? SelectedExposable { get; set; }

    // ----- loop selection -----
    /// <summary>The stretch drawn in the lanes with the right mouse button, seconds; null without one. It belongs to
    /// the screen, not to the show: it is not saved and not an undo step.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLoopRange), nameof(LoopText))]
    public partial (double From, double To)? LoopRange { get; private set; }
    public bool HasLoopRange => LoopRange != null;
    public string LoopText => LoopRange is { } r ? $"{r.From:0.00} – {r.To:0.00} s" : "";
    /// <summary>Play only <see cref="LoopRange"/>, again and again, while there is one.</summary>
    [ObservableProperty] public partial bool LoopSelection { get; set; } = true;
    /// <summary>The stretch playback repeats now, kept inside the timeline; null plays straight through.</summary>
    private (double From, double To)? Looping =>
        LoopSelection && LoopRange is { } r && Math.Min(r.To, Length) - r.From >= MinClipSeconds ? (r.From, Math.Min(r.To, Length)) : null;

    /// <summary>Makes the stretch between the two times (in either order, snapped, kept inside the timeline) the loop
    /// selection. A stretch too short to play clears it.</summary>
    public void SetLoopRange(double a, double b)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b)) return;
        double from = Math.Clamp(Snap(Math.Min(a, b)), 0, Length), to = Math.Clamp(Snap(Math.Max(a, b)), 0, Length);
        LoopRange = to - from >= MinClipSeconds ? (from, to) : null;
        Changed?.Invoke();
    }

    /// <summary>Forgets the loop selection: playback runs to the end again.</summary>
    [RelayCommand]
    public void ClearLoopRange()
    {
        LoopRange = null;
        Changed?.Invoke();
    }

    private bool UsesAudio => Music != null && _player != null;
    private double Now => UsesAudio ? _player!.PositionSeconds : _clock.PositionSeconds;
    // The engine shows a clock's time late by the speaker latency. Without sound there is nothing to wait for, and paused
    // it shows the playhead: a hair after it, or rounding could put a clip that starts there just out of reach.
    private double EngineTime => !IsPlaying ? Position + _active.LatencySeconds + 1e-9
        : UsesAudio ? _player!.PositionSeconds : _clock.PositionSeconds + _active.LatencySeconds;

    /// <summary>Changes the show while neither engine renders a frame.</summary>
    private void Edit(Action change)
    {
        lock (_output.Sync)
            if (_view is { } view) lock (view.Sync) change();
            else change();
    }

    /// <returns>Takes the handlers off the engine again.</returns>
    private Action Watch(OutputEngine engine)
    {
        Action status = () =>
        {
            if (engine != _active || !IsOutputOn || _connecting) return; // another screen's output, or the engine stopping what played before
            Status = engine.StatusText;
            if (engine.Status != OutputStatus.Stopped) return;
            IsOutputOn = false; // it stopped by itself
            _listed = null;
            Pause();
            DropView();
        };
        Action<Rgb[]> rendered = frame =>
        {
            if (IsOutputOn && engine == _active && In3D) Colors = frame;
        };
        engine.StatusChanged += status;
        engine.FrameRendered += rendered;
        return () =>
        {
            engine.StatusChanged -= status;
            engine.FrameRendered -= rendered;
        };
    }

    /// <summary>Lets go of the engine that played for the 3D view only, once it has stopped.</summary>
    private void DropView()
    {
        if (_view is not { IsRunning: false }) return;
        _unwatchView?.Invoke();
        var session = _viewSession;
        (_unwatchView, _viewSession) = (null, null);
        if (_active == _view) _active = _output;
        Edit(() => _view = null);
        if (session != null) _ = session.DisposeAsync().AsTask(); // virtual devices: nothing to wait for
    }

    public void Refresh()
    {
        string? current = Selected?.Id;
        try { InstallationChoice.Reload(Installations, _workspace); }
        catch (Exception e) { Status = e.Message; }
        var now = InstallationChoice.Pick(Installations, _settings.LastInstallationId, current);
        bool same = Selected == now;
        Selected = now;
        if (same) LoadSelected(); // it may have been edited on another screen
    }

    public override void Entered()
    {
        _away = false;
        Refresh();
        SyncShow();
        _ = AttachMusic(); // the calibration or a scene's music may have left another sound in the player
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) => Tick());
        _timer.Start();
    }

    /// <summary>Reads again what the scene part of the Show screen may have changed in the open show (it edits the
    /// same one). Undo there brings new objects: the timeline that was selected and the playhead stay where they were.</summary>
    public void SyncShow()
    {
        if (!ReferenceEquals(_show, _document.Show) || !_show.Timelines.SequenceEqual(Timelines) || !_show.Groups.SequenceEqual(Groups.Select(g => g.Definition)))
        {
            int at = SelectedTimeline is { } selected ? Timelines.IndexOf(selected) : 0;
            double position = Position;
            SetShow();
            if (at > 0 && at < Timelines.Count) SelectedTimeline = Timelines[at];
            SetPlayhead(position);
        }
        else
        {
            ShowName = _document.Name;
            RebuildScenes();
            Library.Reload(); // the scene part may have made, renamed or removed a designed effect
            Rebuild();        // and the designer its parameters: clip titles and the selected clip's panel follow
            Validate();
        }
    }

    /// <summary>Leaving the screen stops playback and switches off the lights this screen lit.</summary>
    public override Task LeaveAsync()
    {
        _away = true;
        _timer?.Stop();
        return Stop();
    }

    partial void OnSelectedChanged(InstallationChoice? value) => LoadSelected();

    private void LoadSelected()
    {
        _startFailed = false;
        if (IsOutputOn) return; // the view must keep matching the frames; the next start reads it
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
        BuildEditor();
        UpdateHandles(); // also when no editor was built
        DrawPlayhead();
    }

    // ----- show, timelines -----

    partial void OnShowNameChanged(string value) => _document.Name = value ?? "";

    /// <summary>Shows the open show (again), from its first timeline.</summary>
    private void SetShow()
    {
        var show = _document.Show;
        _show = _ctx.Show = show;
        ShowName = _document.Name;
        RebuildScenes();
        if (show.Timelines.Count == 0) show.Timelines.Add(NewTimeline(1));
        Timelines.Clear();
        foreach (var timeline in show.Timelines) Timelines.Add(timeline);
        RebuildGroups(null);
        EditingGroup = null;
        SelectedTimeline = null; // so that choosing the first one below always counts as a change
        SelectedTimeline = Timelines[0];
        Library.Reload();
        Validate();
    }

    private static Timeline NewTimeline(int number) =>
        new() { Name = $"Timeline {number}", Length = 30, Tracks = [new Track { Name = "Track 1" }] };

    [RelayCommand]
    private void AddTimeline()
    {
        var timeline = NewTimeline(Timelines.Count + 1);
        Operation(null, () => Edit(() => _show.Timelines.Add(timeline)));
        Timelines.Add(timeline);
        EditingGroup = null;
        SelectedTimeline = timeline;
    }

    partial void OnSelectedTimelineChanged(Timeline? oldValue, Timeline? newValue)
    {
        if (newValue == null) return; // the list is being rebuilt
        TargetChanged();
        OnPropertyChanged(nameof(MusicName));
        if (!_restoring && !_away) _ = AttachMusic(); // while another screen shows, the player is that screen's
    }

    partial void OnEditingGroupChanged(GroupDefinition? value) => TargetChanged();

    /// <summary>Another timeline or group is shown: from its start, and it is what plays from here on.</summary>
    private void TargetChanged()
    {
        if (_restoring) return; // undo and redo show the result themselves, with the playhead where it is
        Pause();
        _document.EndStep();
        LoopRange = null; // it was drawn on what showed before
        foreach (var clip in Clips) clip.IsSelected = false;
        Exposed.Clear();
        foreach (var e in EditingGroup?.Exposed ?? []) Exposed.Add(e);
        Rebuild();
        SetPlayhead(0);
        if (IsOutputOn && !_connecting && Current is { } current) _active.Play(current, _engineClock, UsesAudio ? Analysis : null);
    }

    // ----- music -----

    [RelayCommand]
    private async Task OpenMusic()
    {
        try
        {
            if (_picker != null && await _picker.PickMusicAsync() is { } path) await LoadMusicAsync(path);
        }
        catch (Exception e) { Status = NetText.OneLine(e.Message, 120, "…"); }
    }

    /// <summary>Makes the file the selected timeline's music: analysed (or read from the analysis kept), shown, and
    /// played with the timeline. A timeline shorter than the song grows to its length.</summary>
    public async Task LoadMusicAsync(string path)
    {
        if (SelectedTimeline is not { } timeline) return;
        if (_music == null)
        {
            Status = "Music cannot be played here.";
            return;
        }
        if (ProjectPackage.IsNetworkPath(path))
        {
            Status = NetworkMusic(path);
            return;
        }
        await Stop();
        try
        {
            string hash = await Task.Run(() => Hash(path));
            Operation(null, () => Edit(() => (timeline.MusicPath, timeline.MusicHash) = (path, hash)));
            OnPropertyChanged(nameof(MusicName));
            await AttachMusic();
            if (Analysis is { } analysis && SelectedTimeline == timeline && EditingGroup == null && Length < analysis.Duration)
                Operation("music length", () => SetLength(analysis.Duration));
        }
        catch (Exception e) { Status = e.Message; }
    }

    [RelayCommand]
    private void RemoveMusic()
    {
        if (SelectedTimeline is not { } timeline) return;
        Pause();
        Operation(null, () => Edit(() => (timeline.MusicPath, timeline.MusicHash) = (null, null)));
        Analysis = null;
        OnPropertyChanged(nameof(MusicName));
        Changed?.Invoke();
    }

    private static string NetworkMusic(string path) =>
        $"'{path}' is on another computer and is not opened: the timeline plays without music. Copy the file to this computer and choose it with 'Music…'.";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, long, DateTime), string> Hashes = new();

    /// <summary>The file's content hash; read once for as long as the file keeps its size and time of change.</summary>
    private static string Hash(string path)
    {
        var info = new FileInfo(path);
        return Hashes.GetOrAdd((info.FullName, info.Length, info.LastWriteTimeUtc), _ =>
        {
            using var file = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        });
    }

    private Task _attaching = Task.CompletedTask;
    private (Timeline? Timeline, string? Path) _attachingFor;

    /// <summary>Done once the music of the selected timeline is in the player (or was found to be missing): what was
    /// asked for last, also from <see cref="Entered"/> and a change of timeline, which do not wait for it.</summary>
    public Task MusicAttached => _attaching;

    /// <summary>Gets the selected timeline's music analysed and into the player. Never throws. Asked again for the same
    /// music while that is under way, it is the same task: a second pass would load the player and seek once more,
    /// after whatever the user did since.</summary>
    private Task AttachMusic()
    {
        var wanted = (SelectedTimeline, SelectedTimeline?.MusicPath);
        if (!_attaching.IsCompleted && _attachingFor == wanted) return _attaching;
        _attachingFor = wanted;
        return _attaching = AttachMusicOnce();
    }

    private async Task AttachMusicOnce()
    {
        var timeline = SelectedTimeline;
        try
        {
            if (_music == null || timeline?.MusicPath is not { } path)
            {
                Analysis = null;
                return;
            }
            if (ProjectPackage.IsNetworkPath(path)) // before anything touches the file: even asking whether it exists contacts that computer
            {
                Analysis = null;
                Status = NetworkMusic(path);
                return;
            }
            if (!File.Exists(path))
            {
                Analysis = null;
                Status = $"The music '{Path.GetFileName(path)}' is not there any more: the timeline plays without it.";
                return;
            }
            if (_music.FilePath != path || _music.Analysis == null)
            {
                if (IsPlaying) Pause();
                await _music.LoadAsync(path);
            }
            if (SelectedTimeline != timeline) return;
            if (_music.FilePath != path || _music.Analysis is not { } analysis)
            {
                Analysis = null;
                Status = _music.Status;
                return;
            }
            if (!ReferenceEquals(Analysis, analysis))
            {
                Analysis = analysis;
                SetPlayhead(Position);
            }
            string hash = await Task.Run(() => Hash(path));
            if (timeline.MusicHash is { } made && made != hash)
                Status = $"'{Path.GetFileName(path)}' changed since this timeline was made: the beats may have moved.";
            Changed?.Invoke();
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>The beat nearest to <paramref name="t"/>, counting the very start as one; <paramref name="t"/> itself without beats.</summary>
    public static double NearestBeat(double t, double[] beats)
    {
        if (beats.Length == 0) return t;
        int i = Array.BinarySearch(beats, t);
        if (i >= 0) return t;
        i = ~i; // the first beat after t
        double before = i > 0 ? beats[i - 1] : 0, after = i < beats.Length ? beats[i] : double.PositiveInfinity;
        return t - before <= after - t ? before : after;
    }

    /// <summary>Where a clip edge dropped at <paramref name="t"/> seconds goes.</summary>
    public double Snap(double t) => SnapToBeats && Music is { } analysis ? NearestBeat(t, analysis.Beats) : t;

    // ----- tracks and clips -----

    private static string TitleOf(Effect effect, Show show) => effect is GroupInstanceEffect copy
        ? "Group: " + (show.Groups.Find(g => g.Id == copy.DefinitionId)?.Name ?? "(missing)")
        : effect is DesignedEffectInstance use ? show.Designs?.Find(d => d?.Id == use.DefinitionId)?.Name ?? "(missing effect)"
        : EffectNames.GetValueOrDefault(effect.GetType(), effect.GetType().Name);

    /// <summary>Reads tracks and clips again from <see cref="Current"/>; what was selected stays selected.</summary>
    private void Rebuild()
    {
        var selectedTrack = SelectedTrack?.Track;
        var primary = SelectedClip?.Clip;
        var known = Clips.ToDictionary(c => c.Clip); // a clip keeps its view model, so references to it stay good
        _selecting = true;
        Tracks.Clear();
        Clips.Clear();
        var tracks = Current?.Tracks ?? [];
        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            Tracks.Add(new TrackViewModel(track, change =>
            {
                Operation((track, "name"), () => Edit(change));
                Changed?.Invoke();
            }));
            foreach (var clip in tracks[i].Clips)
            {
                string title = TitleOf(clip.Content, _show);
                if (known.TryGetValue(clip, out var vm)) vm.Load(i, title);
                Clips.Add(vm ?? new ClipViewModel(clip, i, title, Store));
            }
        }
        SelectedClip = Clips.FirstOrDefault(c => c.Clip == primary);
        SelectedTrack = Tracks.FirstOrDefault(t => t.Track == selectedTrack) ?? Tracks.FirstOrDefault();
        _selecting = false;
        BuildEditor();
        OnPropertyChanged(nameof(Length));
        OnPropertyChanged(nameof(TimeText));
        Changed?.Invoke();
    }

    /// <summary>Writes a clip's numbers (kept within what a clip can be) to the show.</summary>
    private void Store(ClipViewModel vm) => Operation((vm.Clip, "numbers"), () =>
    {
        var clip = vm.Clip;
        static double Number(double v, double min) => double.IsFinite(v) ? Math.Max(v, min) : min;
        var (start, duration) = Fit(Number(vm.Start, 0), Number(vm.Duration, MinClipSeconds), moved: vm.Start != clip.Start);
        Edit(() =>
        {
            // Keys from before they stretched with their clip: from now on they do.
            if (duration != clip.Duration)
                foreach (var (name, keys) in clip.Content.Params.Where(p => p.Value is KeyframeParam { Length: null }).ToList())
                    clip.Content.Params[name] = (KeyframeParam)keys with { Length = clip.Duration };
            (clip.Start, clip.Duration, clip.FadeIn, clip.FadeOut) = (start, duration, Number(vm.FadeIn, 0), Number(vm.FadeOut, 0));
        });
        vm.Load(vm.TrackIndex, vm.Title); // what was out of range shows as it was stored
        if (vm == SelectedClip && Editor is { } editor) // its key strips span the clip
        {
            _ctx.ClipSeconds = clip.Duration;
            editor.SpanChanged();
        }
        Changed?.Invoke();
    });

    /// <summary>Where a clip asked to be at <paramref name="start"/> for <paramref name="duration"/> seconds ends up.
    /// A timeline grows to hold it. A group does not: its length is what its copies loop, crop and stretch by, so
    /// the clip is kept inside and <see cref="Status"/> says so.</summary>
    /// <param name="moved">The start is what changed: the clip keeps its length if it can and moves back in.</param>
    private (double Start, double Duration) Fit(double start, double duration, bool moved)
    {
        if (start + duration <= Length) return (start, duration);
        if (EditingGroup == null)
        {
            SetLength(start + duration);
            return (start, duration);
        }
        start = Math.Min(start, Math.Max(0, Length - (moved ? Math.Min(duration, Length) : MinClipSeconds)));
        duration = Math.Max(MinClipSeconds, Math.Min(duration, Length - start));
        Status = KeptInside("The clip was");
        return (start, duration);
    }

    /// <summary>Selects the clip alone, or with <paramref name="add"/> adds it to (or takes it out of) the selection;
    /// null selects nothing.</summary>
    public void Select(ClipViewModel? clip, bool add = false)
    {
        _document.EndStep();
        if (!add)
            foreach (var c in Clips) c.IsSelected = false;
        if (clip != null) clip.IsSelected = !add || !clip.IsSelected;
        ShowSelected(clip is { IsSelected: true } ? clip : Clips.LastOrDefault(c => c.IsSelected));
    }

    /// <summary>Makes <paramref name="clip"/> (one of the selected ones, or null) the clip the side panel shows.</summary>
    private void ShowSelected(ClipViewModel? clip)
    {
        _selecting = true;
        SelectedClip = clip;
        if (clip != null) SelectedTrack = Tracks[clip.TrackIndex];
        _selecting = false;
        BuildEditor();
        Changed?.Invoke();
    }

    /// <summary>Selects the track (and no clip), to edit its blending and masks or to add clips to it.</summary>
    public void SelectTrack(int index)
    {
        if (index < 0 || index >= Tracks.Count) return;
        Select(null);
        SelectedTrack = Tracks[index];
    }

    partial void OnSelectedTrackChanged(TrackViewModel? value)
    {
        BuildEditor();
        Changed?.Invoke();
    }

    /// <summary>Puts the clip's start at <paramref name="start"/> seconds (snapped) on the track with that index. If it is
    /// one of the selected clips, all of them move along (see <see cref="Shift"/>).</summary>
    // ponytail: clips on one track may be dropped onto each other (both then play); refuse or push when that annoys.
    public void MoveClip(ClipViewModel clip, double start, int trackIndex) => Shift(clip, Snap(start), trackIndex, change => Operation((clip.Clip, "move"), change));

    /// <summary>An arrow key moves the selected clips: by one frame, with <paramref name="far"/> the clip the side panel
    /// shows goes from beat to beat (1 s without beats) and the others move along; and by whole tracks. It does not snap.
    /// Presses in quick succession are one undo step.</summary>
    /// <returns>False if no clip is selected.</returns>
    public bool NudgeClips(int steps, bool far, int tracks)
    {
        if (SelectedClip is not { } clip) return false;
        double start = clip.Start;
        if (steps != 0)
            start = !far ? start + steps * FrameSeconds
                : Music is { Beats.Length: > 0 } ? BeatFrom(start, steps) ?? (steps > 0 ? start : 0)
                : start + steps * KeyStepSeconds;
        Shift(clip, start, clip.TrackIndex + tracks, change => _document.Operation("nudge", change, TimeSpan.FromSeconds(1)));
        return true;
    }

    /// <summary>Moves <paramref name="clip"/> there, and with it the other selected clips if it is selected, all by the same
    /// time and number of tracks: when one of them is at the start, at the end of a group or on the outermost track, none
    /// goes further. A timeline grows at its end.</summary>
    /// <param name="step">Runs the change as an undo step.</param>
    private void Shift(ClipViewModel clip, double start, int trackIndex, Action<Action> step)
    {
        if (Current is not { } current || !double.IsFinite(start)) return;
        List<ClipViewModel> moved = clip.IsSelected ? [.. Clips.Where(c => c.IsSelected)] : [clip];
        double from = clip.Start - moved.Min(c => c.Start), end = moved.Max(c => c.End);
        double to = EditingGroup == null ? double.PositiveInfinity : clip.Start + Math.Max(0, Length - end);
        if (start > to) Status = KeptInside(moved.Count == 1 ? "The clip was" : "The clips were");
        start = Math.Clamp(start, from, to);
        double by = start - clip.Start;
        int rows = Math.Clamp(trackIndex - clip.TrackIndex, -moved.Min(c => c.TrackIndex), current.Tracks.Count - 1 - moved.Max(c => c.TrackIndex));
        if (by == 0 && rows == 0) return;
        step(() =>
        {
            if (EditingGroup == null && end + by > Length) SetLength(end + by);
            Edit(() =>
            {
                foreach (var c in moved)
                {
                    c.Clip.Start = c == clip ? start : Math.Max(0, c.Start + by);
                    if (rows == 0) continue;
                    current.Tracks[c.TrackIndex].Clips.Remove(c.Clip);
                    current.Tracks[c.TrackIndex + rows].Clips.Add(c.Clip);
                }
            });
            foreach (var c in moved) c.Load(c.TrackIndex + rows, c.Title);
            if (rows != 0 && SelectedClip is { } shown && moved.Contains(shown)) SelectedTrack = Tracks[shown.TrackIndex];
            Changed?.Invoke();
        });
    }

    private string KeptInside(string what) =>
        $"{what} kept inside the group's {Length:0.##} s. To make '{EditingGroup?.Name}' longer, change its Length.";

    /// <summary>A drag in the lanes ended: the next one is an undo step of its own.</summary>
    public void EndDrag() => _document.EndStep();

    /// <summary>Drags the clip's start (<paramref name="left"/>) or its end to <paramref name="time"/> seconds
    /// (snapped); the other edge stays.</summary>
    public void ResizeClip(ClipViewModel clip, bool left, double time) => Operation((clip.Clip, left ? "start" : "end"), () =>
    {
        double edge = Math.Max(0, Snap(time));
        if (left)
        {
            edge = Math.Min(edge, clip.End - MinClipSeconds);
            clip.Place(edge, clip.End - edge);
        }
        else clip.Duration = Math.Max(MinClipSeconds, edge - clip.Start);
    });

    [RelayCommand]
    private void AddTrack() => Operation(null, () =>
    {
        if (Current is not { } current) return;
        var track = new Track { Name = $"Track {current.Tracks.Count + 1}" };
        Edit(() => current.Tracks.Add(track));
        Rebuild();
        SelectTrack(Tracks.Count - 1);
    });

    /// <summary>The lights follow the music: the spectrum by height, with a pulse on every beat added on top.</summary>
    public static IReadOnlyList<Track> MusicTracks(double length) =>
    [
        new Track { Name = "Spectrum", Clips = [new Clip { Duration = length, Content = new SpectrumByHeight() }] },
        new Track { Name = "Beat", Blend = BlendMode.Add, Clips = [new Clip { Duration = length, Content = new BeatPulse { Params = { ["floor"] = new ConstantParam(0) } } }] },
    ];

    /// <summary>Adds <see cref="MusicTracks"/> over the whole length, as one undo step.</summary>
    [RelayCommand(CanExecute = nameof(HasMusic))]
    private void AddMusicTracks() => Operation(null, () =>
    {
        if (Current is not { } current) return;
        var tracks = MusicTracks(Length);
        Edit(() => current.Tracks.AddRange(tracks));
        Rebuild();
        SelectTrack(Tracks.Count - 1);
    });

    /// <summary>Removes the selected track with its clips.</summary>
    [RelayCommand]
    private void RemoveTrack() => Operation(null, () =>
    {
        if (Current is not { } current || SelectedTrack is not { } track) return;
        Forget(track.Track.Clips);
        Edit(() => current.Tracks.Remove(track.Track));
        Rebuild();
        Validate();
    });

    /// <summary>Places <see cref="SelectedEffect"/> at the playhead on the selected track, two seconds long (to the beat).</summary>
    [RelayCommand]
    private void AddClip()
    {
        if (SelectedEffect is { } info) Place(info.Create(), 2);
    }

    /// <summary>Length of a clip made by dropping an effect onto the lanes, seconds (to the beat).</summary>
    public const double DroppedClipSeconds = 4;

    /// <summary>An effect from the list was dropped onto the lanes: a new clip of it starts at <paramref name="time"/>
    /// seconds (snapped) on the track with that index, <see cref="DroppedClipSeconds"/> long. One undo step.</summary>
    public void DropEffect(EffectInfo info, double time, int trackIndex) => Operation(null, () =>
    {
        if (Current == null) return;
        if (Tracks.Count == 0) AddTrack();
        SelectTrack(Math.Clamp(trackIndex, 0, Tracks.Count - 1));
        Place(info.Create(), DroppedClipSeconds, double.IsFinite(time) ? time : 0);
    });

    /// <param name="at">Where the clip starts, seconds; the playhead if left out.</param>
    private void Place(Effect content, double seconds, double? at = null) => Operation(null, () =>
    {
        if (Current is not { } current) return;
        if (SelectedTrack == null) AddTrack();
        var track = SelectedTrack!.Track;
        double start = Math.Max(0, Snap(at ?? Position)), end = Snap(start + seconds);
        var (from, duration) = Fit(start, end - start >= MinClipSeconds ? end - start : seconds, moved: true);
        var clip = new Clip { Start = from, Duration = duration, Content = content };
        Edit(() => track.Clips.Add(clip));
        Rebuild();
        Select(Clips.First(c => c.Clip == clip));
        ShowPlaced(from, duration);
    });

    /// <summary>A clip was put on the lanes: it is shown. A playhead that stands elsewhere goes to its start.</summary>
    private void ShowPlaced(double start, double duration)
    {
        if (!IsPlaying && (Position < start || Position >= start + duration)) SetPlayhead(start);
        ShowOnLights();
    }

    /// <summary>The show's scenes (made in the scene editor), for <see cref="PlaceSceneCommand"/>.</summary>
    public ObservableCollection<Scene> Scenes { get; } = [];
    [ObservableProperty] public partial Scene? SelectedScene { get; set; }

    private void RebuildScenes()
    {
        var selected = SelectedScene;
        Scenes.Clear();
        foreach (var scene in _document.Show.Scenes) Scenes.Add(scene);
        SelectedScene = Scenes.FirstOrDefault(s => s == selected) ?? Scenes.FirstOrDefault();
    }

    /// <summary>Places the selected scene at the playhead, four seconds long (to the beat): every layer that is
    /// switched on becomes a clip on a new track with the layer's blending and masks. The clips are copies of the
    /// layers and are left selected, ready to be grouped.</summary>
    [RelayCommand]
    private void PlaceScene() => Operation(null, () =>
    {
        if (Current is not { } current || SelectedScene is not { } scene) return;
        // Not a copy of the group that is being edited: a group cannot contain itself.
        var layers = scene.Layers.Where(l => l.Enabled && !(l.Content is GroupInstanceEffect copy && copy.DefinitionId == EditingGroup?.Id)).ToList();
        if (layers.Count == 0)
        {
            Status = $"'{scene.Name}' has no layers to place.";
            return;
        }
        double start = Math.Max(0, Snap(Position)), end = Snap(start + 4);
        var (from, duration) = Fit(start, end - start >= MinClipSeconds ? end - start : 4, moved: true);
        var tracks = layers.Select((layer, i) => new Track
        {
            Name = layers.Count == 1 ? scene.Name : $"{scene.Name} {i + 1}",
            Blend = layer.Blend, Opacity = layer.Opacity, Priority = layer.Priority, Mask = layer.Mask, WhiteLight = layer.WhiteLight,
            Clips =
            [
                new Clip
                {
                    Start = from, Duration = duration,
                    Content = System.Text.Json.JsonSerializer.Deserialize<Effect>(System.Text.Json.JsonSerializer.Serialize(layer.Content, Json), Json)!,
                },
            ],
        }).ToList();
        Edit(() => current.Tracks.AddRange(tracks));
        Rebuild();
        var placed = tracks.Select(t => t.Clips[0]).ToHashSet();
        foreach (var clip in Clips) clip.IsSelected = placed.Contains(clip.Clip);
        ShowSelected(Clips.Last(c => c.IsSelected));
        ShowPlaced(from, duration);
        Status = $"Placed '{scene.Name}' as {tracks.Count} clip(s) on tracks of their own. They are copies: later changes to the scene do not reach them.";
    });

    /// <summary>Removes the selected clips.</summary>
    [RelayCommand]
    private void RemoveClips() => Operation(null, () =>
    {
        if (Current is not { } current) return;
        var gone = Clips.Where(c => c.IsSelected).Select(c => c.Clip).ToList();
        if (gone.Count == 0) return;
        Forget(gone);
        Edit(() =>
        {
            foreach (var track in current.Tracks) track.Clips.RemoveAll(gone.Contains);
        });
        Rebuild();
        Validate();
    });

    /// <summary>Clips of the edited group are going away: what the group exposed of them goes too.</summary>
    private void Forget(IEnumerable<Clip> clips)
    {
        if (EditingGroup == null) return;
        var ids = clips.Select(c => c.Id).ToHashSet();
        foreach (var exposed in Exposed.Where(e => ids.Contains(e.ClipId)).ToList()) Unexpose(exposed);
    }

    // ----- groups -----

    private void RebuildGroups(GroupDefinition? select)
    {
        Groups.Clear();
        foreach (var group in _show.Groups) Groups.Add(new GroupViewModel(group, change => Operation((group, "name"), () => Edit(change))));
        SelectedGroup = Groups.FirstOrDefault(g => g.Definition == select) ?? Groups.FirstOrDefault();
    }

    /// <summary>Every effect placed in the show: on scenes, timelines and in groups.</summary>
    private IEnumerable<Effect> Contents() =>
        _show.Scenes.SelectMany(s => s.Layers).Select(l => l.Content)
            .Concat(_show.Timelines.Concat(_show.Groups.Select(g => g.Content)).SelectMany(t => t.Tracks).SelectMany(t => t.Clips).Select(c => c.Content));

    private IEnumerable<GroupInstanceEffect> Copies() => Contents().OfType<GroupInstanceEffect>();

    /// <summary>What group copies and uses of designed effects refer to that is not there.</summary>
    private void Validate()
    {
        var problems = new List<string>();
        if (Contents().OfType<DesignedEffectInstance>().Any(use => _show.Designs?.Exists(d => d?.Id == use.DefinitionId) != true))
            problems.Add(DesignedEffectInstance.MissingDesign);
        foreach (var copy in Copies())
            if (_show.Groups.Find(g => g.Id == copy.DefinitionId) is not { } definition)
                problems.Add("A group copy refers to a group that is not in the show; it draws nothing.");
            else if (copy.Overrides.Keys.Where(name => definition.Exposed.TrueForAll(e => e.Name != name)).ToList() is { Count: > 0 } unknown)
                problems.Add($"Group '{definition.Name}' has no adjustable parameter {string.Join(", ", unknown.Select(n => $"'{n}'"))}; the value set on a copy is ignored.");
        Notice = problems.Count == 0 ? null : string.Join("\n", problems.Distinct());
    }

    /// <summary>Turns the selected clips into a group and puts one copy of it where they were, on a track of its own.
    /// The clips keep their tracks' blending and masks inside the group.</summary>
    [RelayCommand]
    private void GroupSelection() => Operation(null, () =>
    {
        if (Current is not { } current) return;
        var clips = Clips.Where(c => c.IsSelected).Select(c => c.Clip).ToHashSet();
        if (clips.Count == 0)
        {
            Status = "Select the clips to group first (Ctrl+click selects several).";
            return;
        }
        double from = clips.Min(c => c.Start), to = clips.Max(c => c.Start + c.Duration);
        int number = _show.Groups.Count + 1;
        while (_show.Groups.Exists(g => g.Name == $"Group {number}")) number++;
        var group = new GroupDefinition { Name = $"Group {number}", Length = to - from, Content = { Name = $"Group {number}", Length = to - from } };
        var copy = new Clip { Start = from, Duration = to - from, Content = new GroupInstanceEffect { DefinitionId = group.Id, TimeMode = GroupTimeMode.Stretch } };
        Edit(() =>
        {
            var sources = current.Tracks.Where(t => t.Clips.Exists(clips.Contains)).ToList();
            foreach (var track in sources)
            {
                var inner = new Track { Id = track.Id, Name = track.Name, Blend = track.Blend, Opacity = track.Opacity, Priority = track.Priority, Mask = track.Mask, WhiteLight = track.WhiteLight };
                inner.Clips.AddRange(track.Clips.Where(clips.Contains));
                track.Clips.RemoveAll(clips.Contains);
                foreach (var clip in inner.Clips) clip.Start -= from;
                group.Content.Tracks.Add(inner);
            }
            _show.Groups.Add(group);
            var own = new Track { Name = group.Name, Priority = sources.Max(t => t.Priority), Clips = [copy] };
            // A modifier that stays outside goes on changing the clips it changed.
            foreach (var applies in current.Tracks.SelectMany(t => t.Clips).Select(c => c.AppliesTo).OfType<List<string>>().Where(ids => sources.Exists(t => ids.Contains(t.Id)))) applies.Add(own.Id);
            current.Tracks.Add(own);
        });
        RebuildGroups(group);
        Rebuild();
        Select(Clips.First(c => c.Clip == copy));
        Status = $"Made '{group.Name}'. Place more copies with 'Place a copy at playhead'; 'Edit clip group' changes them all.";
    });

    /// <summary>Shows the selected group's content in the lanes: what is changed there changes every copy.</summary>
    [RelayCommand]
    private void EditGroup()
    {
        if (SelectedGroup is { } group) EditingGroup = group.Definition;
    }

    /// <summary>Opens the group that copy plays, as <see cref="EditGroupCommand"/> does.</summary>
    public void OpenGroup(ClipViewModel clip)
    {
        if (clip.Clip.Content is not GroupInstanceEffect copy) return;
        if (Groups.FirstOrDefault(g => g.Definition.Id == copy.DefinitionId) is not { } group)
        {
            Status = "The group this copy plays is not in the show.";
            return;
        }
        SelectedGroup = group;
        EditGroup();
    }

    /// <summary>Back to the timeline.</summary>
    [RelayCommand]
    private void CloseGroup() => EditingGroup = null;

    /// <summary>Places a copy of the selected group at the playhead on the selected track, as long as the group.</summary>
    [RelayCommand]
    private void PlaceCopy()
    {
        if (SelectedGroup is not { } group) return;
        if (group.Definition == EditingGroup)
        {
            Status = "A group cannot contain itself.";
            return;
        }
        Place(new GroupInstanceEffect { DefinitionId = group.Definition.Id, TimeMode = GroupTimeMode.Stretch }, group.Definition.Length > 0 ? group.Definition.Length : 1);
    }

    /// <summary>Gives the selected copy a group of its own ("… copy"): editing either group no longer changes the other.</summary>
    [RelayCommand]
    private void MakeIndependent() => Operation(null, () =>
    {
        if (_copy is not { } copy) return;
        try
        {
            Edit(() => _show.Detach(copy));
        }
        catch (ArgumentException e)
        {
            Status = e.Message;
            return;
        }
        var own = _show.Groups.Find(g => g.Id == copy.DefinitionId);
        RebuildGroups(own);
        Rebuild(); // clip titles
        Status = $"The copy now plays its own group '{own?.Name}'.";
    });

    partial void OnCopyTimeModeChanged(GroupTimeMode value)
    {
        if (!_loadingCopy && _copy is { } copy) Operation(null, () => Edit(() => copy.TimeMode = value));
    }

    /// <summary>Drops the selected copy's values for parameters its group does not expose.</summary>
    [RelayCommand]
    private void RemoveUnknownOverrides() => Operation(null, () =>
    {
        if (_copy is not { } copy || _show.Groups.Find(g => g.Id == copy.DefinitionId) is not { } definition) return;
        Edit(() =>
        {
            foreach (string name in copy.Overrides.Keys.Where(n => definition.Exposed.TrueForAll(e => e.Name != n)).ToList()) copy.Overrides.Remove(name);
        });
        BuildEditor();
        Validate();
    });

    /// <summary>Makes <see cref="SelectedExposable"/> of the selected clip adjustable on the copies of the edited group.</summary>
    [RelayCommand]
    private void Expose() => Operation(null, () =>
    {
        if (EditingGroup is not { } group || SelectedClip is not { } clip || SelectedExposable is not { } param) return;
        if (group.Exposed.Exists(e => e.ClipId == clip.Clip.Id && e.ParamName == param)) return;
        string label = BallViewModel.ParamLabel(param);
        string name = $"{clip.Title} {label}";
        for (int n = 2; group.Exposed.Exists(e => e.Name == name); n++) name = $"{clip.Title} {label} {n}";
        var exposed = new ExposedParam(name, clip.Clip.Id, param);
        Edit(() => group.Exposed.Add(exposed));
        Exposed.Add(exposed);
    });

    /// <summary>The parameter is no longer adjustable; the values copies had set for it are dropped.</summary>
    // ponytail: an exposed parameter cannot be renamed (the copies' values hang on the name); remove and expose again.
    [RelayCommand]
    private void Unexpose(ExposedParam exposed) => Operation(null, () =>
    {
        if (EditingGroup is not { } group) return;
        Edit(() =>
        {
            group.Exposed.Remove(exposed);
            foreach (var copy in Copies().Where(c => c.DefinitionId == group.Id)) copy.Overrides.Remove(exposed.Name);
        });
        Exposed.Remove(exposed);
    });

    /// <summary>The selected clip is a modifier: it may be limited to some tracks (<see cref="Clip.AppliesTo"/>).</summary>
    [ObservableProperty] public partial bool IsModifierSelected { get; private set; }
    /// <summary>The selected modifier changes everything below it; else only the ticked <see cref="TargetTracks"/>.</summary>
    [ObservableProperty] public partial bool AllTracks { get; set; } = true;
    /// <summary>The other tracks, with a tick on those the selected modifier changes. Empty while it changes everything below it.</summary>
    public ObservableCollection<TrackCheck> TargetTracks { get; } = [];

    partial void OnAllTracksChanged(bool value)
    {
        if (_building || SelectedTrack?.Track is not { } own || Current is not { } current) return;
        // Starts with the tracks below it ticked: what it changed so far.
        SetTargets(value ? null : [.. current.Tracks.OrderBy(t => t.Priority).TakeWhile(t => t != own).Select(t => t.Id)]);
        BuildEditor();
    }

    private void StoreTargets() => SetTargets([.. TargetTracks.Where(t => t.IsOn).Select(t => t.Track.Track.Id)]);

    private void SetTargets(List<string>? ids)
    {
        if (SelectedClip is not { Clip: { Content: Modifier } clip }) return;
        Operation(null, () => Edit(() => clip.AppliesTo = ids));
        Changed?.Invoke();
        ShowOnLights();
    }

    /// <summary>Builds what the side panel shows for the selected track and clip.</summary>
    private void BuildEditor()
    {
        if (_selecting) return;
        _building = true;
        try { _document.Quiet(BuildEditorCore); } // what the editors set while they are built is no undo step
        finally { _building = false; }
    }

    private void BuildEditorCore()
    {
        var track = SelectedTrack?.Track;
        var clip = SelectedClip?.Clip;
        _proxyTrack = track;
        _proxy = track == null ? null : new Layer
        {
            Content = clip?.Content ?? new TrackSettings(), Blend = track.Blend, Opacity = track.Opacity, Mask = track.Mask, Priority = track.Priority, WhiteLight = track.WhiteLight,
        };
        _ctx.ClipSeconds = clip?.Duration ?? Length;
        Editor = _proxy == null ? null : new LayerViewModel(_proxy, _ctx);

        IsModifierSelected = clip?.Content is Modifier;
        AllTracks = clip?.AppliesTo == null;
        TargetTracks.Clear();
        if (IsModifierSelected && clip!.AppliesTo is { } ids)
            foreach (var other in Tracks.Where(t => t.Track != track)) TargetTracks.Add(new TrackCheck(other, ids.Contains(other.Track.Id), StoreTargets));

        _copy = clip?.Content as GroupInstanceEffect;
        var definition = _copy == null ? null : _show.Groups.Find(g => g.Id == _copy.DefinitionId);
        IsCopySelected = _copy != null;
        CopyGroupName = definition?.Name ?? "(missing group)";
        _loadingCopy = true;
        CopyTimeMode = _copy?.TimeMode ?? default;
        _loadingCopy = false;
        Overrides.Clear();
        foreach (var exposed in definition?.Exposed ?? []) Overrides.Add(new OverrideViewModel(exposed, _copy!, definition!, change => Operation((_copy, exposed.Name), () => Edit(change)), _show));
        var unknown = definition == null ? [] : _copy!.Overrides.Keys.Where(n => definition.Exposed.TrueForAll(e => e.Name != n)).ToList();
        UnknownOverrides = unknown.Count == 0 ? null
            : $"This copy has values for {string.Join(", ", unknown.Select(n => $"'{n}'"))}, which the group does not expose: they do nothing.";

        ListExposable();
    }

    /// <summary>The selected clip's parameters, a ball's after the others and in the order of the balls.</summary>
    private void ListExposable()
    {
        var clip = SelectedClip?.Clip;
        string? selected = SelectedExposable;
        ExposableParams = EditingGroup != null && clip != null
            ? [.. Names(clip.Content).OrderBy(k => k.IndexOf('.') is > 0 and var dot && int.TryParse(k.AsSpan(0, dot), out int ball) ? ball : 0).ThenBy(k => k)]
            : [];
        SelectedExposable = selected != null && ExposableParams.Contains(selected) ? selected : ExposableParams.FirstOrDefault();

        // A use of a designed effect: the design's numbers, also those the use has no value of its own for yet.
        IEnumerable<string> Names(Effect effect) => effect is DesignedEffectInstance use
            ? (_show.Designs?.Find(d => d?.Id == use.DefinitionId)?.Params ?? []).Where(p => p is { Name: not null, Type: DesignParamType.Number }).Select(p => p.Name).Distinct()
            : effect.Params.Keys;
    }

    // ----- undo -----

    /// <summary>The open show has a change to take back: one history, shared with the scene editor (<see cref="ShowDocument"/>).</summary>
    public bool CanUndo => _document.CanUndo;
    public bool CanRedo => _document.CanRedo;

    private static System.Text.Json.JsonSerializerOptions Json
    {
        get
        {
            EffectRegistry.EnsureRegistered();
            return EffectJson.Options;
        }
    }

    /// <summary>Runs a change to the show as one undo step. Changes inside it belong to the step;
    /// a step with the same <paramref name="joins"/> as the one before (a drag, a slider) joins that one.</summary>
    private void Operation(object? joins, Action change)
    {
        if (_restoring) _document.Quiet(change);
        else _document.Operation(joins, change);
    }

    /// <summary>Takes back the last change to the show (up to 50), whichever screen made it.</summary>
    [RelayCommand]
    private void Undo() => Step(_document.Undo);

    [RelayCommand]
    private void Redo() => Step(_document.Redo);

    private void Step(Func<Action<Action>, bool> step)
    {
        int timeline = SelectedTimeline is { } selected ? Timelines.IndexOf(selected) : 0;
        string? group = EditingGroup?.Id;
        _restoring = true;
        try
        {
            if (!step(Edit)) return; // into the same show object: it is what the engine and the scene editor hold
            if (_show.Timelines.Count == 0) _show.Timelines.Add(NewTimeline(1));
            Timelines.Clear();
            foreach (var t in _show.Timelines) Timelines.Add(t);
            RebuildGroups(null);
            foreach (var clip in Clips) clip.IsSelected = false;
            EditingGroup = _show.Groups.Find(g => g.Id == group);
            SelectedTimeline = Timelines[Math.Clamp(timeline, 0, Timelines.Count - 1)];
        }
        finally
        {
            _restoring = false;
        }
        RebuildScenes();
        Library.Reload(); // a designed effect may have come back or gone
        Exposed.Clear();
        foreach (var e in EditingGroup?.Exposed ?? []) Exposed.Add(e);
        Rebuild();
        Validate();
        OnPropertyChanged(nameof(MusicName));
        if (Position > Length) SetPlayhead(Length);
        if (IsOutputOn && !_connecting && Current is { } current) _active.Play(current, _engineClock, UsesAudio ? Analysis : null);
        _ = AttachMusic(); // the music may be part of what came back
    }

    // ----- playback -----

    /// <summary>Starts the output on the selected installation unless this screen already plays, and has it play
    /// <see cref="Current"/> at the playhead.</summary>
    /// <returns>False if it could not start; <see cref="Status"/> says why.</returns>
    /// <param name="quiet">Say only what goes wrong.</param>
    private Task<bool> EnsureStarted(bool quiet = false)
    {
        if (IsOutputOn) return _connecting ? _starting : Task.FromResult(true);
        return _starting = StartOutput(_starting, quiet);
    }

    private async Task<bool> StartOutput(Task<bool> before, bool quiet)
    {
        int stops = _stops;
        await before;    // a start that was stopped is still giving up
        await _stopping; // and a stop that is still switching the lights off comes first
        if (stops != _stops) return false;
        if (IsOutputOn) return true; // another start got in meanwhile
        IsOutputOn = _connecting = true;
        try
        {
            if (!OnLights && !In3D) throw new InvalidOperationException("Tick 'On the real lights' or '3D' to choose where to play.");
            if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first (create one on the Installations screen).");
            var inst = _workspace.LoadInstallation(choice.Id);
            if (_loadedId != choice.Id) // picked while the output was on. Not otherwise: a slider that is being dragged would be built anew
            {
                SetInstallation(inst);
                _loadedId = choice.Id;
            }
            if (!quiet) Status = "Connecting…";
            if (UsesAudio) _music?.Calibration.RefreshDevice(); // the delay of the device the sound comes out of now
            if (OnLights) _active = _output;
            else
            {
                // The same engine on stand-in devices: what the 3D view shows is rendered exactly as for the lights.
                _viewSession = new DeviceSession((_, address) =>
                {
                    var d = inst.Devices.First(d => d.Address == address);
                    return new VirtualDevice(d.Id, d.PixelCount, d.Format);
                }, _time);
                _active = new OutputEngine(_viewSession, _time, _post) { LatencySeconds = _output.LatencySeconds };
                _unwatchView = Watch(_active);
                Edit(() => _view = _active);
            }
            await _active.StartAsync(inst, _show, Math.Clamp(Fps, 1, 60), owner: "the Show screen");
            if (!IsOutputOn || Current is not { } current) // stopped or left while connecting
            {
                IsOutputOn = false;
                await _active.StopAsync();
                DropView();
                return false;
            }
            _active.Play(current, _engineClock, UsesAudio ? Analysis : null);
            _settings.LastInstallationId = choice.Id;
            _startFailed = false;
            if (!quiet) Status = _active.StatusText;
            return true;
        }
        catch (OperationCanceledException)
        {
            IsOutputOn = false; // stopped while connecting: the stop says what there is to say
            Status = "Stopped.";
            DropView();
            return false;
        }
        catch (Exception e)
        {
            IsOutputOn = false;
            _startFailed = true;
            Status = quiet ? $"{e.Message} Press ▶ to try the lights again." : e.Message;
            DropView();
            return false;
        }
        finally
        {
            _connecting = false;
        }
    }

    /// <summary>The user moved the playhead, added a clip or changed one: the real lights (if ticked) come on and hold the
    /// playhead's frame, in place of the effect list's preview if one plays. Lights that did not answer are not tried
    /// again by this: it comes many times a second while something is dragged.</summary>
    private void ShowOnLights()
    {
        bool listed = _listed != null;
        _listed = null;
        if (listed && IsOutputOn)
        {
            _active.StopPreview();
            if (!_connecting) Status = _active == _output ? PausedText : "Paused.";
        }
        if (!IsOutputOn && OnLights && !_away && !_startFailed && Selected != null && Current != null && _starting.IsCompleted) _ = Hold();

        async Task Hold()
        {
            string said = Status;
            if (await EnsureStarted(quiet: true) && !IsPlaying && Status == said) Status = PausedText;
        }
    }

    /// <summary>Plays from the playhead (from the start if it is at the end), or pauses: the lights then hold the
    /// playhead's frame and follow it when it is dragged.</summary>
    [RelayCommand]
    private async Task PlayPause()
    {
        if (IsPlaying)
        {
            PauseByUser();
            return;
        }
        if (_listed != null) // Play ends the effect list's preview
        {
            _listed = null;
            _active.StopPreview();
        }
        bool wasOn = IsOutputOn;
        _document.EndStep(); // edits before and after it are not one undo step
        if (Current == null || !await EnsureStarted()) return;
        try
        {
            if (Looping is { } loop)
            {
                if (Now < loop.From || Now >= loop.To - 0.01) SetPlayhead(loop.From);
            }
            else if (Now >= Length - 0.01) SetPlayhead(0);
            if (UsesAudio) _player!.Play();
            else _clock.Play();
            IsPlaying = true;
            if (wasOn) Status = _active.StatusText; // it said "Paused"
        }
        catch (Exception e)
        {
            if (!wasOn) await Stop(); // this press switched the lights on for music that did not start: off again
            Status = e.Message;
        }
    }

    private void Pause()
    {
        try
        {
            _clock.Pause();
            if (IsPlaying) _player?.Pause(); // also when the timeline it played for was just left
        }
        catch (Exception e) { Status = e.Message; }
        IsPlaying = false;
    }

    /// <summary>What <see cref="Status"/> says after the user paused with the real lights on, in place of the engine's "Playing on …".</summary>
    public const string PausedText = "Paused. The lights hold the playhead's frame.";

    private void PauseByUser()
    {
        Pause();
        if (IsOutputOn) Status = _active == _output ? PausedText : "Paused."; // in the 3D view only, no light holds anything
    }

    /// <summary>Plays an effect from the effect list alone, looping, on the lights and in the 3D view (a modifier on a
    /// simple effect below it); a playing timeline pauses for it. Null ends that: the lights hold the playhead's frame
    /// again if the output was on before, else they go off. Play and Stop end it too.</summary>
    public async Task PreviewEffect(EffectInfo? info)
    {
        if (info == null)
        {
            if (_listed == null) return;
            _listed = null;
            if (!_listedWasOn) await Stop();
            else if (IsOutputOn) _active.StopPreview();
            return;
        }
        if (_listed == null) _listedWasOn = IsOutputOn;
        _listed = info;
        if (IsPlaying) Pause(); // the playhead waits; the preview must not run against a playing timeline
        if (!await EnsureStarted())
        {
            _listed = null;
            return;
        }
        // The one clicked last, if several were while connecting; none if the focus left meanwhile.
        if (_listed is { } now) _active.Preview(Controls.EffectDemoView.DemoScene(now), DroppedClipSeconds, loop: true);
    }

    /// <summary>Moves the playhead by <paramref name="notches"/> steps of the tilt wheel, forwards if positive: from
    /// beat to beat (the very start counts as one) when the music has beats and <see cref="SnapToBeats"/> is on, else
    /// by <see cref="WheelStepSeconds"/> each.</summary>
    public void StepPlayhead(double notches) => Step(notches, SnapToBeats, WheelStepSeconds);

    /// <summary>Shift+arrow: from beat to beat whenever the music has beats (the snap switch is for the wheel), else
    /// by <see cref="KeyStepSeconds"/> each. Playback goes on from there.</summary>
    public void StepBeat(int beats) => Step(beats, true, KeyStepSeconds);

    /// <summary>Pauses and moves the playhead by whole frames of <see cref="Fps"/>, no further than the ends. With
    /// the output on the lights hold that frame.</summary>
    public void StepFrame(int frames)
    {
        if (IsPlaying)
        {
            PauseByUser();
            CatchUp();
        }
        // Onto the frame grid: back from between two frames goes to the start of the frame the playhead is in.
        if (frames < 0 && Position - FrameNumber * FrameSeconds > 1e-6) frames++;
        Seek((FrameNumber + frames) * FrameSeconds);
    }

    /// <summary>Brings <see cref="Position"/> to where playback is now: it is as old as the last <see cref="Tick"/>.</summary>
    private void CatchUp()
    {
        try { Position = Math.Clamp(Now, 0, Length); }
        catch (Exception) { /* the player is gone: the last known place stands */ }
    }

    private void Step(double notches, bool byBeats, double seconds)
    {
        if (notches == 0 || !double.IsFinite(notches)) return;
        if (IsPlaying) CatchUp();
        Seek(!byBeats || Music is not { Beats.Length: > 0 } ? Position + notches * seconds
            : BeatFrom(Position, notches) ?? (notches > 0 ? Length : 0));
    }

    /// <summary>The beat that many beats after (or before) <paramref name="time"/>; null past the last or the first one.</summary>
    private double? BeatFrom(double time, double notches)
    {
        var beats = Music?.Beats ?? [];
        const double same = 1e-6; // closer than this the time is on the beat
        int count = Math.Max(1, (int)Math.Round(Math.Abs(notches)));
        int at = notches > 0 ? Array.FindIndex(beats, b => b > time + same) : Array.FindLastIndex(beats, b => b < time - same);
        if (at < 0) return null;
        at += notches > 0 ? count - 1 : 1 - count;
        return at >= 0 && at < beats.Length ? beats[at] : null;
    }

    /// <summary>One notch of the tilt wheel without beats to go by.</summary>
    public const double WheelStepSeconds = 0.25;
    /// <summary>One Shift+arrow step without beats to go by.</summary>
    public const double KeyStepSeconds = 1;

    /// <summary>The user moves the playhead: the music follows, and the lights show its frame.</summary>
    [RelayCommand]
    private void Seek(double seconds)
    {
        SetPlayhead(seconds);
        ShowOnLights();
    }

    /// <summary>Moves the playhead and the music without switching anything on; lights that are on follow.</summary>
    internal void SetPlayhead(double seconds)
    {
        seconds = double.IsFinite(seconds) ? Math.Clamp(seconds, 0, Length) : 0;
        try
        {
            _clock.Seek(seconds);
            if (UsesAudio) _player!.Seek(seconds);
        }
        catch (Exception e) { Status = e.Message; }
        Position = seconds;
        _music?.Resync(); // the beats skipped over do not count
    }

    /// <summary>Follows the clock: the playhead, the end of the loop selection (where playback starts over at its
    /// beginning), and the end of the timeline (or of the music), where playback stops and the lights go off. Runs about 30 times a second while the screen shows.</summary>
    public void Tick()
    {
        _music?.Tick(); // its meters and beat count follow what plays here
        if (!IsPlaying) return;
        double now;
        bool ended;
        try
        {
            now = Now;
            ended = now >= Length || UsesAudio && !_player!.IsPlaying;
        }
        catch (Exception) { return; }
        if (Looping is { } loop && (ended || now >= loop.To))
        {
            // Around again: the playhead, the music and (through the clock they read) the lights go back to the start.
            SetPlayhead(loop.From);
            try
            {
                if (UsesAudio && !_player!.IsPlaying) _player.Play(); // the song had ended inside the selection
            }
            catch (Exception e)
            {
                // The sound cannot start again: no going round and failing 30 times a second. The lights hold the frame.
                Pause();
                Status = e.Message;
            }
            return;
        }
        Position = Math.Min(now, Length);
        if (ended) _ = Stop();
    }

    /// <summary>Stops playback and the output and switches the lights off. Leaves alone what another screen plays.</summary>
    [RelayCommand]
    private async Task Stop()
    {
        _stops++;
        _listed = null;
        Pause();
        if (IsOutputOn)
        {
            IsOutputOn = false;
            _stopping = SwitchOff();
        }
        await _stopping; // also a stop begun earlier (the end of the timeline): done means the lights are off

        // Never faults: a stop that failed must not make every later start and stop fail with it.
        async Task SwitchOff()
        {
            try
            {
                var engine = _active;
                await engine.StopAsync();
                Status = engine.StatusText is { Length: > 0 } text ? text : "Stopped.";
                DropView();
            }
            catch (Exception e) { Status = e.Message; }
        }
    }
}
