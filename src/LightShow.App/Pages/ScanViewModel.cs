using System.Collections.ObjectModel;
using System.Numerics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Controls;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>One camera stop in the list.</summary>
/// <param name="Placed">Whether the solve found where the camera stood; null = not solved yet.</param>
public sealed record StopItem(int Number, int Decoded, bool? Placed)
{
    public override string ToString() => $"View {Number}: {Decoded} LEDs" + (Placed == false ? " — could not be placed" : "");
}

/// <summary>The scan wizard: pick an installation and a mode (tree in 3D from several camera stops, or wall in 2D from
/// one), capture stops, look at the result, save. All devices of the installation are scanned together. The stops are
/// saved with the installation, so one more can be added later. Nothing lights up before a stop is captured; no error
/// leaves this class, they end up in <see cref="Status"/>.</summary>
public sealed partial class ScanViewModel : PageViewModel, IInstallationPage
{
    /// <summary>Stops a walk around a tree should have.</summary>
    public const int SuggestedStops = 8;

    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly ICameraSource? _camera;
    private readonly DeviceSession _session;
    private readonly OutputEngine? _output;
    private readonly Action<Action> _post;
    private readonly List<StopObservations> _stops = [];
    private List<double?> _angles = []; // one per stop
    private string[] _chain = [];       // the devices (ScanSolver.Chain) the stops in memory count their LEDs through
    private ScanSolution? _solution;
    private int _previewPending;
    private bool _loading;
    private string? _opened;

    /// <summary>How long the camera gets to adjust: after a capture had to start it, and to the lit string before the first picture.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(1.5);
    /// <summary>Camera movement during a stop (pixels) above which it is to be taken again; see <see cref="StopCaptureService.RetakeDriftPixels"/>.</summary>
    public float RetakeDriftPixels { get; init; } = new StopCaptureService().RetakeDriftPixels;
    /// <summary>How long the camera gets to open and to deliver its first picture, each.</summary>
    public TimeSpan CameraStartTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <param name="camera">Null on a platform without a camera service (demo mode still works).</param>
    /// <param name="session">Where the devices are connected: the same objects the other screens use.</param>
    /// <param name="output">Stopped before a stop is captured, so nothing else drives the lights meanwhile.</param>
    /// <param name="post">Runs an action on the UI thread; tests pass a direct call.</param>
    public ScanViewModel(Workspace workspace, AppSettings settings, ICameraSource? camera, DeviceSession session, OutputEngine? output = null,
        Action<Action>? post = null) : base("Scan")
    {
        (_workspace, _settings, _camera, _session, _output) = (workspace, settings, camera, session, output);
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        if (camera != null) camera.FrameArrived += OnFrame;
        Refresh();
    }

    private void OnFrame(GrayImage frame)
    {
        // Drop frames while the UI is still busy with the last one.
        if (Interlocked.Exchange(ref _previewPending, 1) == 0)
            _post(() => { Preview = frame; _previewPending = 0; });
    }

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeIndex), nameof(IsTree))]
    public partial ScanMode Mode { get; set; }
    /// <summary>0 = tree (3D), 1 = wall (2D).</summary>
    public int ModeIndex { get => (int)Mode; set => Mode = (ScanMode)Math.Clamp(value, 0, 1); }
    public bool IsTree => Mode == ScanMode.Tree3D;

    /// <summary>Height of the lit part of the tree in meters; the 3D scan is scaled to it.</summary>
    [ObservableProperty] public partial double TreeHeight { get; set; } = 2.0;
    /// <summary>Width of the lit area in meters; the wall scan is scaled to it.</summary>
    [ObservableProperty] public partial double WallWidth { get; set; } = 1.0;

    /// <summary>Try the whole flow without hardware: simulated lights on a simulated tree (or wall), a simulated camera.
    /// The installation's real devices are not touched.</summary>
    [ObservableProperty] public partial bool Demo { get; set; }

    /// <summary>Take each pattern's picture as soon as the camera shows the change (at most 1.5 s), instead of after the hold.</summary>
    [ObservableProperty] public partial bool WaitForChange { get; set; } = true;
    /// <summary>Milliseconds a pattern is held before its picture is taken: the first two always, the rest if <see cref="WaitForChange"/> is off.</summary>
    [ObservableProperty] public partial int HoldMs { get; set; } = 400;
    /// <summary>Brightness of the scan patterns, 0..1.</summary>
    [ObservableProperty] public partial double Brightness { get; set; } = 0.5;

    /// <summary>Fix the camera's exposure at <see cref="Exposure"/> instead of leaving it automatic. A dark picture in
    /// which only the lights stand out decodes far better than a well-lit room.</summary>
    [ObservableProperty] public partial bool ManualExposure { get; set; } = true;
    /// <summary>In the camera's own steps (webcams: log2 of seconds); lower = darker.</summary>
    [ObservableProperty] public partial double Exposure { get; set; } = -8;
    [ObservableProperty] public partial double ExposureMin { get; private set; } = -11;
    [ObservableProperty] public partial double ExposureMax { get; private set; } = -2;
    /// <summary>False if the camera's exposure cannot be set: on Linux (no control there), or by the running camera.</summary>
    [ObservableProperty] public partial bool CanSetExposure { get; private set; } = !OperatingSystem.IsLinux();

    /// <summary>What the exposure setting is on this platform: a fixed exposure time (Windows), a correction of the
    /// camera's automatic exposure (Android), or nothing (Linux).</summary>
    public static string ExposureLabel =>
        OperatingSystem.IsAndroid() ? "Darker picture (exposure compensation, darker = left)"
        : OperatingSystem.IsLinux() ? "Fixed exposure (not available on Linux)"
        : "Fixed exposure (darker = left)";

    public static string ExposureTip =>
        OperatingSystem.IsAndroid() ? "The phone's automatic exposure stays on and is shifted darker by this much. Move it left until only the lights stand out."
        : OperatingSystem.IsLinux() ? "The camera's exposure cannot be set from here on Linux. Darken the room, or set the exposure with the camera's own tool (e.g. v4l2-ctl)."
        : "Fixes the webcam's exposure time. Move it left until the picture is nearly black and only the lights stand out.";

    partial void OnManualExposureChanged(bool value) => ApplyExposure();
    partial void OnExposureChanged(double value)
    {
        if (LightShow.App.Controls.NumberText.Clamp(value, ExposureMin, ExposureMax) is var inRange && inRange != value) Exposure = inRange; // comes back here
        else ApplyExposure();
    }

    partial void OnBrightnessChanged(double value)
    {
        if (LightShow.App.Controls.NumberText.Clamp(value, 0.05, 1) is var inRange && inRange != value) Brightness = inRange;
    }

    private void ApplyExposure()
    {
        if (_camera is not { IsRunning: true }) return;
        try
        {
            CanSetExposure = _camera.ExposureRange is not null;
            if (_camera.ExposureRange is not var (min, max)) return;
            (ExposureMin, ExposureMax) = (min, max);
            if (!_camera.SetExposure(ManualExposure ? (int)Math.Round(Math.Clamp(Exposure, min, max)) : null))
                Status = "The camera did not take the exposure setting.";
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>Save the captured frames and decoder statistics of each stop to <c>scan-debug/</c> in the workspace.</summary>
    [ObservableProperty] public partial bool SaveDebugFrames { get; set; }

    public ObservableCollection<string> Cameras { get; } = [];
    [ObservableProperty] public partial int CameraIndex { get; set; }
    [ObservableProperty] public partial GrayImage? Preview { get; private set; }

    partial void OnTreeHeightChanged(double value) => SizeChanged(ScanMode.Tree3D);
    partial void OnWallWidthChanged(double value) => SizeChanged(ScanMode.Wall2D);

    /// <summary>A result is solved for one size: with another it must be computed again before it can be saved.</summary>
    private void SizeChanged(ScanMode of)
    {
        if (_loading || _solution?.Mode != of) return;
        SetSolution(null);
        Status = "The size changed: compute the positions again before saving.";
    }

    /// <summary>What happens now, or what went wrong.</summary>
    [ObservableProperty] public partial string Status { get; private set; } = "";
    /// <summary>What to do next.</summary>
    [ObservableProperty] public partial string Guidance { get; private set; } = "";
    /// <summary>How many LEDs the stops so far have identified.</summary>
    [ObservableProperty] public partial string DecodedText { get; private set; } = "";
    /// <summary>Something about the solved result the user should know (<c>ReconstructionResult.Warning</c>), else null.</summary>
    [ObservableProperty] public partial string? Warning { get; private set; }
    /// <summary>Set while the saved installation has hand-corrected LEDs, which saving a scan throws away.</summary>
    [ObservableProperty] public partial string? RescanWarning { get; private set; }

    public ObservableCollection<StopItem> Stops { get; } = [];
    /// <summary>The circle around the tree in 30° sectors, true where a stop covers it; null until two stops are solved.</summary>
    [ObservableProperty] public partial IReadOnlyList<bool>? Coverage { get; private set; }
    /// <summary>Where the placed stops stand around the tree, in degrees.</summary>
    [ObservableProperty] public partial IReadOnlyList<double>? StopAngles { get; private set; }

    [ObservableProperty] public partial IReadOnlyList<Vector3>? Positions { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<Rgb>? Colors { get; private set; }
    /// <summary>The camera stops of the solved result, drawn into the 3D view.</summary>
    [ObservableProperty] public partial IReadOnlyList<CameraFrustum>? Frustums { get; private set; }

    /// <summary>A solved result is showing that <see cref="SaveCommand"/> would save.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool HasResult { get; private set; }

    /// <summary>A stop is being captured or positions are being computed: installation, mode, demo and the stops are locked.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(SolveCommand), nameof(RemoveLastStopCommand), nameof(StartOverCommand), nameof(ConfirmCommand), nameof(StopCameraCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>Stops were captured or removed since the last save. Outside demo mode they are kept in a draft file
    /// (<c>&lt;id&gt;.stops.draft.json</c>) and come back when the installation is opened again.</summary>
    [ObservableProperty] public partial bool Unsaved { get; private set; }

    /// <summary>A question waiting for <see cref="ConfirmCommand"/> or <see cref="DismissCommand"/>, else null.</summary>
    [ObservableProperty] public partial string? ConfirmText { get; private set; }
    private Func<Task>? _confirmed;

    private void Ask(string question, Func<Task> yes) => (ConfirmText, _confirmed) = (question, yes);
    private bool NotBusy() => !IsBusy;

    /// <summary>Yes to <see cref="ConfirmText"/>.</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task Confirm()
    {
        var yes = _confirmed;
        Dismiss();
        return yes?.Invoke() ?? Task.CompletedTask;
    }

    /// <summary>No to <see cref="ConfirmText"/>.</summary>
    [RelayCommand]
    private void Dismiss() => (ConfirmText, _confirmed) = (null, null);

    /// <summary>Reads the installation list again and shows the installation every screen shares. With a capture
    /// running or stops that are not saved it stays with its own: <see cref="Entered"/> asks before they go.</summary>
    [RelayCommand]
    public void Refresh()
    {
        string? shared = IsBusy || Unsaved ? null : _settings.LastInstallationId, current = Selected?.Id; // before the list is emptied: a picker bound to it lets go of the selection
        _loading = true; // rebuilding the list must not throw away the stops captured so far
        try
        {
            InstallationChoice.Reload(Installations, _workspace);
        }
        catch (Exception e) { Status = e.Message; }
        var before = Selected;
        Selected = InstallationChoice.Pick(Installations, shared, current);
        _loading = false;
        if (Selected?.Id != before?.Id) Load();
        else if (!IsBusy && Selected is { } same)
            try { StopsFit(_workspace.LoadInstallation(same.Id)); } // its devices may have been changed on the Installations screen
            catch (Exception e) { Status = e.Message; }
    }

    /// <summary>Whether the stops in memory were captured for the devices the installation has now. If not, the
    /// installation is read again, which drops them (their LED ids would land on the wrong LEDs), and
    /// <see cref="Status"/> says so.</summary>
    /// <returns>False if stops were dropped: whatever was about to use them must not go on.</returns>
    private bool StopsFit(Installation inst)
    {
        if (_chain.SequenceEqual(ScanSolver.Chain(inst))) return true;
        bool dropped = _stops.Count > 0;
        Load();
        if (dropped && Status.Length == 0)
            Status = "The installation's devices changed since its views were captured: the views were dropped, the scan starts from the beginning.";
        return !dropped;
    }

    /// <summary>The user changed installation, mode or demo, which changes what the stops in memory are worth. While a
    /// capture runs the change is undone. With unsaved stops it is undone and asked about; yes does it.</summary>
    private void Changing<T>(T old, T value, Action<T> set, string question, Action apply)
    {
        if (_loading) return;
        void Set(T v)
        {
            _loading = true;
            try { set(v); }
            finally { _loading = false; }
        }
        if (!IsBusy && !Unsaved) { Dismiss(); apply(); return; }
        _post(() => Set(old)); // posted: the control that made the change is still in the middle of it
        if (IsBusy) Status = "Wait until the capture is done, or cancel it.";
        else Ask(question, () => { Set(value); apply(); return Task.CompletedTask; });
    }

    private string Kept(int n) => $"{Are(n)} " + (Demo ? "lost" : "kept and offered again when you come back");

    /// <summary>"1 view" or "3 views".</summary>
    internal static string Views(int n) => n == 1 ? "1 view" : $"{n} views";
    internal static string UnsavedViews(int n) => Views(n).Replace(" view", " unsaved view");
    internal static string Are(int n) => n == 1 ? "is" : "are";

    partial void OnSelectedChanged(InstallationChoice? oldValue, InstallationChoice? newValue) =>
        Changing(oldValue, newValue, v => Selected = v, $"Leave this installation? Its {UnsavedViews(_stops.Count)} {Kept(_stops.Count)}.", Load);

    // Stops of a walk around a tree are no use for a wall, and the other way round.
    partial void OnModeChanged(ScanMode oldValue, ScanMode newValue) =>
        Changing(oldValue, newValue, v => Mode = v, $"Change what is scanned? The {UnsavedViews(_stops.Count)} {Are(_stops.Count)} thrown away.", Forget);

    // Simulated stops and real ones are never mixed.
    partial void OnDemoChanged(bool oldValue, bool newValue) =>
        Changing(oldValue, newValue, v => Demo = v, $"Switch demo mode? The {UnsavedViews(_stops.Count)} {Are(_stops.Count)} {(oldValue ? "lost" : "kept and offered again when demo mode is off")}.", Load);

    /// <summary>Shows the selected installation as it was saved, with the stops of its scan ready to be added to:
    /// the unsaved ones of last time if there are any, else the saved ones.</summary>
    private void Load()
    {
        _stops.Clear();
        _angles = [];
        _chain = [];
        SetSolution(null);
        Dismiss();
        (Positions, Colors, RescanWarning, Unsaved) = (null, null, null, false);
        string notice = "";
        void Take(SavedStops s) { _stops.AddRange(s.Stops); _angles = [.. s.Angles]; }
        if (Selected is { } choice)
            try
            {
                var inst = _workspace.LoadInstallation(choice.Id);
                Show(inst.Leds);
                int manual = inst.Leds.Count(l => l.Status == LedStatus.Manual);
                RescanWarning = manual == 0 ? null
                    : $"{manual} LEDs were placed by hand. Saving a scan computes all positions again: those are lost.";
                bool scanned = inst.Leds.Any(l => l.Confidence > 0);
                string[] chain = _chain = ScanSolver.Chain(inst);
                bool Fits(SavedStops s) => s.Version <= SavedStops.CurrentVersion && s.Stops.Count > 0 && s.Stops.Count == s.Angles.Count && s.Chain.SequenceEqual(chain);
                _loading = true;
                if (scanned) Mode = inst.Mode;
                if (scanned && inst.Mode == ScanMode.Tree3D) TreeHeight = inst.Height;
                if (!Demo && _workspace.LoadStops(choice.Id, draft: true) is { } draft)
                {
                    if (Fits(draft))
                    {
                        Mode = draft.Mode;
                        if (draft.Size > 0 && draft.Mode == ScanMode.Tree3D) TreeHeight = draft.Size;
                        else if (draft.Size > 0) WallWidth = draft.Size;
                        Take(draft);
                        Unsaved = true;
                        notice = $"Restored {Views(draft.Stops.Count)}, captured but not saved. Compute the positions and save, add more views, or start over.";
                    }
                    else
                    {
                        _workspace.DeleteStopsDraft(choice.Id);
                        notice = "Unsaved views of an earlier session do not fit this installation's devices any more (or come from a newer version) and were dropped.";
                    }
                }
                else if (scanned && inst.Mode == ScanMode.Tree3D && _workspace.LoadStops(choice.Id) is { } saved)
                {
                    if (saved.Demo != Demo)
                        notice = saved.Demo ? "This installation was scanned in demo mode: a real scan starts from the beginning."
                            : "Demo mode: the views of the real scan are left alone, the demo starts from the beginning.";
                    else if (inst.NeedsRescan || !Fits(saved))
                        notice = "The views saved with this installation do not fit its devices any more (or come from a newer version): the scan starts from the beginning.";
                    else Take(saved);
                }
            }
            catch (Exception e) { notice = e.Message; }
            finally { _loading = false; }
        Status = notice;
        UpdateStops();
        Loaded?.Invoke();
    }

    /// <summary>The selected installation was read (again) and shows as it is saved, with its stops.</summary>
    public event Action? Loaded;

    /// <summary>Shows the installation the Installations screen sent here ("Scan" sets <see cref="AppSettings.LastInstallationId"/>),
    /// else stays with the one that is selected and the stops captured so far.</summary>
    public override void Entered()
    {
        string? opened = _settings.LastInstallationId;
        Refresh();
        if (opened != _opened && Installations.FirstOrDefault(i => i.Id == opened) is { } choice) Selected = choice;
        _opened = opened;
    }

    /// <summary>Leaving the screen cancels a running capture (which switches the lights off) and frees the camera.</summary>
    public override async Task LeaveAsync()
    {
        Cancel();
        await (AddStopCommand.ExecutionTask ?? Task.CompletedTask); // never faults; the lights are off when it ends
        await StopCameraAsync();
    }

    /// <summary>The camera runs for this screen: it was started and shows its picture, or a capture uses it.</summary>
    [ObservableProperty] public partial bool CameraOn { get; private set; }

    /// <summary>The guided scan goes on with the camera after a capture and a save, and stops it itself.</summary>
    internal bool KeepCamera { get; set; }
    /// <summary>The view captured last, if there is one that is part of the scan as it is in memory.</summary>
    internal StopObservations? LastView => _stops.LastOrDefault();
    internal ScanSolution? Solution => _solution;

    /// <summary>The last view the installation was scanned from, if its devices are still the same.</summary>
    internal StopObservations? SavedView(Installation inst)
    {
        try { return Selected is { } choice && _workspace.LoadStops(choice.Id) is { Demo: false } s && s.Chain.SequenceEqual(ScanSolver.Chain(inst)) ? s.Stops.LastOrDefault() : null; }
        catch (Exception) { return null; } // only a help for lining up
    }

    /// <summary>Captures a view without making it part of the scan. Null if that failed: <see cref="Status"/> says why.</summary>
    internal async Task<StopObservations?> CaptureViewAsync(CancellationToken ct)
    {
        StopObservations? seen = null;
        if (!IsBusy && Selected is { } choice)
            await Busy(async () => seen = (await CaptureAsync(_workspace.LoadInstallation(choice.Id), IsTree, demo: false, ct)).Observations);
        return seen;
    }

    /// <summary>Switches the camera off and its picture away. Never throws.</summary>
    internal async Task StopCameraAsync()
    {
        if (_camera == null) return;
        try { await _camera.StopAsync().WaitAsync(CameraStartTimeout); }
        catch (Exception e) { _post(() => Status = e.Message); }
        _post(() => (CameraOn, Preview) = (false, null)); // after the frames that were still on their way
    }

    [RelayCommand(CanExecute = nameof(NotBusy))] // a capture has its own stop, which also switches the lights off
    private async Task StopCamera()
    {
        await StopCameraAsync();
        Status = "The camera is off.";
    }

    private void Show(IReadOnlyList<Led> leds)
    {
        Positions = [.. leds.Select(l => l.Position)];
        Colors = [.. leds.Select(l => LedColors.Of(l.Status))];
    }

    /// <summary>Stops whatever runs: starting the camera, capturing a stop, solving.</summary>
    [RelayCommand]
    private void Cancel()
    {
        StartCameraCancelCommand.Execute(null);
        AddStopCancelCommand.Execute(null);
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private Task StartCamera(CancellationToken ct) => Guarded(async () =>
    {
        Status = "Starting the camera…";
        await EnsureCameraAsync(restart: true, ct);
        Status = "Camera running.";
    });

    private async Task EnsureCameraAsync(bool restart, CancellationToken ct)
    {
        if (_camera == null) throw new InvalidOperationException("This build has no camera support. Demo mode works without one.");
        if (Cameras.Count == 0)
        {
            foreach (string name in _camera.ListCameras()) Cameras.Add(name);
            if (Cameras.Count == 0) throw new InvalidOperationException("No camera found.");
            if (CameraIndex < 0 || CameraIndex >= Cameras.Count) CameraIndex = 0;
        }
        if (!restart && _camera.IsRunning) return;
        int index = Math.Clamp(CameraIndex, 0, Cameras.Count - 1);
        CameraOn = false; // until it is open: a start that fails leaves the camera off
        await _camera.OpenAsync(index, CameraStartTimeout, ct);
        CameraOn = true;
        ApplyExposure();
        if (!restart) await Task.Delay(SettleTime, ct); // started by the capture itself: let the exposure settle before the first picture
    }

    /// <summary>Forgets the stops (the saved ones stay on disk until the next save) to scan from the beginning.
    /// Asks first if some are unsaved.</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private void StartOver()
    {
        if (Unsaved) Ask($"Start over? The {UnsavedViews(_stops.Count)} {Are(_stops.Count)} thrown away.", () => { Forget(); return Task.CompletedTask; });
        else Forget();
    }

    private void Forget()
    {
        _stops.Clear();
        _angles = [];
        SetSolution(null);
        try { if (!Demo && Selected is { } choice) _workspace.DeleteStopsDraft(choice.Id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a leftover draft is offered again, no harm */ }
        Unsaved = false;
        UpdateStops();
        Status = "";
    }

    /// <summary>After a stop was added or removed: unsaved, and (real stops) written to the draft file at once, so
    /// closing the app or a crash loses nothing.</summary>
    private void StopsChanged(string id, Installation inst, ScanMode mode, float size, bool demo)
    {
        Unsaved = _stops.Count > 0;
        if (demo) return;
        if (_stops.Count == 0) _workspace.DeleteStopsDraft(id);
        else _workspace.SaveStops(id, new SavedStops(ScanSolver.Chain(inst), [.. _stops], [.. _angles]) { Mode = mode, Size = size }, draft: true);
    }

    private async Task Busy(Func<Task> body)
    {
        IsBusy = true;
        Dismiss();
        try { await Guarded(body); }
        finally { IsBusy = false; }
    }

    /// <summary>Computes the positions from the stops there are, e.g. after the size changed or stops were restored.</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task Solve() => Busy(async () =>
    {
        if (Selected is not { } choice) return;
        var inst = _workspace.LoadInstallation(choice.Id);
        if (!StopsFit(inst)) return;
        await SolveAsync(inst, Mode, (float)(IsTree ? TreeHeight : WallWidth), CancellationToken.None);
    });

    /// <summary>Takes the newest stop out again (e.g. one that could not be placed) and solves the rest. Asks first if it is unsaved.</summary>
    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task RemoveLastStop()
    {
        if (_stops.Count == 0) return Task.CompletedTask;
        if (!Unsaved) return RemoveLast();
        Ask($"Remove view {_stops.Count}? It is not saved.", RemoveLast);
        return Task.CompletedTask;
    }

    private Task RemoveLast() => Busy(async () =>
    {
        if (Selected is not { } choice || _stops.Count == 0) return;
        var inst = _workspace.LoadInstallation(choice.Id);
        if (!StopsFit(inst)) return;
        var (mode, size, demo) = (Mode, (float)(IsTree ? TreeHeight : WallWidth), Demo);
        _stops.RemoveAt(_stops.Count - 1);
        _angles.RemoveAt(_angles.Count - 1);
        StopsChanged(choice.Id, inst, mode, size, demo);
        await SolveAsync(inst, mode, size, CancellationToken.None);
        StopsChanged(choice.Id, inst, mode, size, demo); // with the new angles
    });

    /// <summary>Captures one camera stop on all devices of the installation and solves all stops so far. In a tree scan
    /// this is also how a saved scan is improved later: the saved stops are still there. Installation, mode, size and
    /// demo are taken as they are when it starts.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private Task AddStop(CancellationToken ct) => IsBusy ? Task.CompletedTask : Busy(async () =>
    {
        if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first (make one on the Installations screen).");
        var inst = _workspace.LoadInstallation(choice.Id);
        if (!StopsFit(inst)) return; // said in Status; the next press captures the first stop of the new scan
        var (mode, tree, demo, size) = (Mode, IsTree, Demo, (float)(IsTree ? TreeHeight : WallWidth));
        if (inst.Leds.Count == 0) throw new InvalidOperationException("The installation has no LEDs. Add a device to it first.");
        if (!(size > 0)) throw new InvalidOperationException(tree ? "The tree height must be above zero." : "The wall width must be above zero.");

        var stop = await CaptureAsync(inst, tree, demo, ct);

        var seen = stop.Observations;
        if (tree && _stops.Count > 0 && (seen.Width, seen.Height) != (_stops[0].Width, _stops[0].Height))
            throw new InvalidOperationException($"This picture is {seen.Width} x {seen.Height}, the earlier views are {_stops[0].Width} x {_stops[0].Height}: " +
                                                "hold the camera the same way round as before (or start over).");
        // A stop during which the camera moved would spoil a 3D solve; a wall has only this one picture, so it is shown.
        if (tree && stop.Retake)
            throw new InvalidOperationException($"The camera moved during this view, so it was not used. Hold it still (lean it on something) and capture " +
                                                $"view {_stops.Count + 1} again from the same spot.");
        if (seen.ById.Count == 0)
            throw new InvalidOperationException("No LED could be identified in this view. Check that the camera sees the lights and the room is " +
                                                "not too bright; try a lower brightness or a longer hold time.");
        if (!tree) { _stops.Clear(); _angles.Clear(); }
        // A wall needs one picture, so the camera is done. For a tree it stays on to aim the next view.
        if (!tree && !demo && !stop.Retake && !KeepCamera) await StopCameraAsync();
        _stops.Add(seen);
        _angles.Add(null);
        StopsChanged(choice.Id, inst, mode, size, demo); // before the solve: the stop is safe whatever happens next
        await SolveAsync(inst, mode, size, ct);
        StopsChanged(choice.Id, inst, mode, size, demo);
        if (stop.Retake) _post(() => Status += " The camera moved during the capture: if the picture looks wrong, hold it still and capture again.");
    });

    /// <summary>Captures one view with the camera (or, in demo mode, a simulated one). The lights are off afterwards.</summary>
    private async Task<StopResult> CaptureAsync(Installation inst, bool tree, bool demo, CancellationToken ct)
    {
        var capture = new StopCaptureService { Warmup = SettleTime, WaitForChange = WaitForChange, Hold = TimeSpan.FromMilliseconds(Math.Max(0, HoldMs)), Brightness = (float)Brightness, RetakeDriftPixels = RetakeDriftPixels };
        void Progress(string s) => _post(() => Status = s);
        StopResult stop;
        if (demo)
        {
            // Simulated lights and a simulated camera that sees them; no waiting, there is nothing to settle.
            Progress("Demo: rendering the camera pictures…");
            var devices = inst.Devices.ToDictionary(d => d.Id, d => new VirtualDevice(d.Id, d.PixelCount));
            int index = _stops.Count;
            var camera = await Task.Run(() =>
            {
                var codes = CodeBook.Create(inst.Leds.Count);
                var frames = tree ? FakeCameraSource.TreeFrames(codes.Count, codes, index) : FakeCameraSource.WallFrames(codes.Count, codes, shakePx: 2);
                return new FakeCameraSource([.. inst.Devices.Select(d => devices[d.Id])], frames, codes);
            }, ct);
            camera.FrameArrived += OnFrame;
            (capture.Warmup, capture.Hold, capture.PassGains) = (TimeSpan.Zero, TimeSpan.Zero, [1f]);
            stop = await capture.CaptureAsync(inst, devices.ToDictionary(d => d.Key, ILightDevice (d) => d.Value), camera, Progress, ct);
        }
        else
        {
            bool on = _camera is { IsRunning: true };
            try
            {
                await EnsureCameraAsync(restart: false, ct);
                Progress("Connecting…");
                if (_output != null) await _output.StopAsync(); // the capture sends its own frames
                // ponytail: the patterns go out through StopCaptureService's own FrameRouter (it must know when a pattern
                // has been sent), not through OutputEngine.PlayFrames, which renders on its own clock.
                using var lease = await _session.AcquireAsync(Title, ct);
                stop = await capture.CaptureAsync(inst, await _session.ConnectAsync(inst, ct), _camera!, Progress, ct);
            }
            finally
            {
                if (!on) await StopCameraAsync(); // nobody was looking at its picture: it ran for this capture only
            }
        }
        if (SaveDebugFrames)
            await Task.Run(() => QuickScan.DumpStop(stop, Path.Combine(_workspace.Root, "scan-debug", DateTime.Now.ToString("yyyyMMdd-HHmmss"))), ct);
        return stop;
    }

    /// <summary>Solves the stops there are (off the UI thread) and shows the result; nothing is saved. If it fails,
    /// the stops keep where the last solve placed them.</summary>
    private async Task SolveAsync(Installation inst, ScanMode mode, float size, CancellationToken ct)
    {
        SetSolution(null);
        bool tree = mode == ScanMode.Tree3D;
        string status = "";
        try
        {
            if (_stops.Count < (tree ? 2 : 1)) return;
            _post(() => Status = "Computing positions…");
            var stops = _stops.ToArray();
            var solution = await Task.Run(() => ScanSolver.Solve(inst, mode, stops, size), ct).WaitAsync(ct);
            if (solution.Result.Success)
            {
                if (tree) _angles = ScanSolver.Angles(solution.Result);
                SetSolution(solution);
                Show(solution.Leds);
                int Count(LedStatus s) => solution.Leds.Count(l => l.Status == s);
                status = $"{Count(LedStatus.Measured)} of {solution.Leds.Count} LEDs measured, {Count(LedStatus.Uncertain)} uncertain (orange), " +
                         $"{Count(LedStatus.Interpolated)} not seen and placed between their neighbours (red). Not saved yet."
                         + (tree && _angles[^1] == null ? $" View {stops.Length} could not be placed: remove it and take it again from a spot nearer to another view." : "");
            }
            else if (_angles[^1] == null && _angles.Any(a => a != null)) // the stops before it did solve
                status = $"View {stops.Length} does not fit the others ({solution.Result.Error}) Remove it and take it again.";
            else
                status = $"Not enough to compute positions yet ({solution.Result.Error}) Add another view from a different side.";
        }
        finally
        {
            _post(() => Status = status);
            UpdateStops();
        }
    }

    private void SetSolution(ScanSolution? solution)
    {
        _solution = solution;
        HasResult = solution != null;
        Warning = solution?.Result.Warning;
        Frustums = solution is { Calibration: { } c }
            ? [.. solution.Result.Cameras.OfType<Scanning.Reconstruction.CameraPose>().Select(p => new CameraFrustum(p.Position,
                Vector3.Transform(Vector3.UnitZ, p.Rotation), Vector3.Transform(-Vector3.UnitY, p.Rotation),
                2 * MathF.Atan(c.ImageHeight / 2f / (float)c.FocalPixels), (float)c.ImageWidth / c.ImageHeight))]
            : null;
    }

    /// <summary>Stop list, coverage, decoded count and guidance from the stops and their angles.</summary>
    private void UpdateStops()
    {
        Stops.Clear();
        bool solved = _angles.Count == _stops.Count && _angles.Any(a => a != null);
        for (int i = 0; i < _stops.Count; i++)
            Stops.Add(new StopItem(i + 1, _stops[i].ById.Count, solved && IsTree ? _angles[i] != null : null));
        Coverage = solved ? ScanSolver.Coverage(_angles) : null;
        StopAngles = solved ? [.. _angles.OfType<double>()] : null;

        var counts = _stops.SelectMany(s => s.ById.Keys).GroupBy(id => id).Select(g => g.Count()).ToArray();
        int total = Positions?.Count ?? 0;
        DecodedText = _stops.Count == 0 ? ""
            : IsTree ? $"Identified so far: {counts.Length} of {total} LEDs, {counts.Count(c => c >= 2)} of them from two or more views."
            : $"Identified: {counts.Length} of {total} LEDs.";
        UpdateGuidance();
    }

    private void UpdateGuidance()
    {
        int n = _stops.Count;
        Guidance =
            Selected == null ? "Make an installation on the Installations screen, then come back to scan it."
            : !IsTree ? (n == 0
                ? "Wall: stand straight in front of the lights so all of them are in the picture, hold the camera still and capture."
                : "Check the picture on the right, then save. Capturing again replaces this view.")
            : n == 0 ? $"View 1 of about {SuggestedStops}: stand 2–3 m from the tree so all of it is in the picture, hold the camera upright and still, and capture."
            : Coverage is not { } covered ? $"View {n + 1} of about {SuggestedStops}: walk an eighth of the way around the tree, same distance, hold still and capture."
            : covered.Contains(false) || n < 6
                ? $"View {n + 1} of about {SuggestedStops}: walk on around the tree and capture. The ring shows which sides have a view ({covered.Count(c => c) * ScanSolver.SectorDegrees}° of 360°)."
                : "The tree is covered all around. Save — or add a view facing the LEDs that are still orange or red.";
    }

    private bool CanSave() => HasResult && !IsBusy;

    /// <summary>Saves the solved positions (for the size they were solved with), the camera calibration and the stops
    /// to the installation. A demo result asks before it replaces a real scan.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task Save() => Guarded(() =>
    {
        if (Selected is not { } choice || _solution is not { } solution) return Task.CompletedTask;
        var inst = _workspace.LoadInstallation(choice.Id);
        if (!StopsFit(inst)) return Task.CompletedTask;
        if (!inst.Leds.Select(l => l.Ref).SequenceEqual(solution.Leds.Select(l => l.Ref)))
            throw new InvalidOperationException("The installation's devices changed since these views were captured. Start over.");
        bool demo = Demo;
        void Write()
        {
            ScanSolver.Apply(inst, solution);
            _workspace.SaveStops(choice.Id, new SavedStops(ScanSolver.Chain(inst), [.. _stops], [.. _angles]) { Mode = solution.Mode, Size = solution.Size, Demo = demo });
            _workspace.SaveInstallation(choice.Id, inst);
            if (!demo) _workspace.DeleteStopsDraft(choice.Id);
            _settings.LastInstallationId = choice.Id;
            if (!demo && !KeepCamera) _ = StopCameraAsync(); // the scan is done; never throws
            (RescanWarning, Unsaved) = (null, false);
            Status = $"Saved: {inst.Leds.Count(l => l.Status == LedStatus.Measured)} of {inst.Leds.Count} LEDs measured, {inst.Leds.Count(l => l.Status == LedStatus.Uncertain)} uncertain."
                     + (solution.Mode == ScanMode.Tree3D ? " To improve it later, come back and add a view." : "");
        }
        if (demo && inst.Leds.Any(l => l.Confidence > 0 || l.Status == LedStatus.Manual) && _workspace.LoadStops(choice.Id)?.Demo != true)
            Ask("This installation has a real scan. Replace it with the simulated demo result?", () => Guarded(() => { Write(); return Task.CompletedTask; }));
        else Write();
        return Task.CompletedTask;
    });

    private async Task Guarded(Func<Task> body)
    {
        try { await body(); }
        catch (OperationCanceledException) { _post(() => Status = "Cancelled. The lights are off."); }
        catch (Exception e) { _post(() => Status = e.Message); }
    }
}
