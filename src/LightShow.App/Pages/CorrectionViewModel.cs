using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Controls;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Effects;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>The color an LED is drawn in for its status, on every screen that shows a scan.</summary>
public static class LedColors
{
    /// <summary>Green measured, orange uncertain, red interpolated (not seen), blue placed by hand.</summary>
    public static Rgb Of(LedStatus status) => status switch
    {
        LedStatus.Measured => new Rgb(0.25f, 0.8f, 0.35f),
        LedStatus.Uncertain => new Rgb(1f, 0.6f, 0f),
        LedStatus.Manual => new Rgb(0.3f, 0.6f, 1f),
        _ => new Rgb(1f, 0.15f, 0.15f),
    };
}

/// <summary>One line of an LED list.</summary>
/// <param name="Index">The LED's place in <see cref="Installation.Leds"/>.</param>
public sealed record LedRow(int Index, string Text)
{
    public override string ToString() => Text;
}

/// <summary>The manual slice check: a slab perpendicular to an axis that the user moves through the installation. The LEDs
/// the stored positions put inside it light up; one that visibly lights ahead of or behind the slab is misplaced.
/// <see cref="Position"/> and <see cref="Thickness"/> are in the display unit (meters, or 0..100 percent of the axis).</summary>
public sealed partial class SliceCheckViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private LedGeometry? _g;
    private CoordinateUnit _unit;
    private bool _setting;

    public SliceCheckViewModel(AppSettings settings)
    {
        _settings = settings;
        _unit = settings.DisplayUnit;
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AppSettings.DisplayUnit) || _unit == settings.DisplayUnit) return;
            var (position, thickness) = Meters(); // the same slab in the other unit
            _unit = settings.DisplayUnit;
            OnPropertyChanged(nameof(Unit));
            Set(position, thickness);
        };
    }

    /// <summary>The slice, the plane in the 3D view or the lit LEDs changed.</summary>
    public event Action? Changed;

    public IReadOnlyList<SliceAxis> Axes { get; } = [SliceAxis.X, SliceAxis.Y, SliceAxis.Z];
    [ObservableProperty] public partial bool IsOn { get; set; }
    [ObservableProperty] public partial SliceAxis Axis { get; set; } = SliceAxis.Y;
    /// <summary>Center of the slab on <see cref="Axis"/>.</summary>
    [ObservableProperty] public partial double Position { get; set; }
    /// <summary>Total width of the slab.</summary>
    [ObservableProperty] public partial double Thickness { get; set; }
    /// <summary>Range of <see cref="Position"/>: the installation's extent on the axis.</summary>
    [ObservableProperty] public partial double Minimum { get; private set; }
    [ObservableProperty] public partial double Maximum { get; private set; } = 100;
    public string Unit => _unit == CoordinateUnit.Percent ? "%" : "m";
    /// <summary>The slab in meters for the 3D view; null while the check is off.</summary>
    [ObservableProperty] public partial SlicePlane? Plane { get; private set; }
    /// <summary>Per LED: is it inside the slab. Null while the check is off.</summary>
    public bool[]? Inside { get; private set; }

    /// <summary>One color per LED: white times <paramref name="brightness"/> inside the slab, black outside; null while the check is off.</summary>
    public Rgb[]? Frame(float brightness) => Inside is { } inside ? [.. inside.Select(i => i ? Rgb.White * brightness : Rgb.Black)] : null;

    /// <summary>The positions the slice is cut from. The first ones put the slab in the middle, a tenth of the axis thick.</summary>
    public void SetGeometry(LedGeometry? g)
    {
        bool first = _g == null || _g.Count != g?.Count;
        _g = g;
        if (g == null || g.Count == 0) { Update(); return; }
        if (first) Center();
        else Set(Meters().Position, Meters().Thickness); // new bounds: same values, clamped to the new range
    }

    partial void OnIsOnChanged(bool value) => Update();
    partial void OnAxisChanged(SliceAxis value) => Center();
    partial void OnPositionChanged(double value)
    {
        if (LightShow.App.Controls.NumberText.Clamp(value, Minimum, Maximum) is var inRange && inRange != value) Position = inRange; // comes back here
        else Update();
    }
    partial void OnThicknessChanged(double value)
    {
        if (!(value >= 0)) Thickness = 0; // comes back here
        else Update();
    }

    private (float Min, float Size) Extent()
    {
        if (_g is not { Count: > 0 } g) return (0, 0);
        float min = Axis switch { SliceAxis.X => g.Min.X, SliceAxis.Y => g.Min.Y, _ => g.Min.Z };
        float max = Axis switch { SliceAxis.X => g.Max.X, SliceAxis.Y => g.Max.Y, _ => g.Max.Z };
        return (min, max - min);
    }

    private (float Position, float Thickness) Meters()
    {
        var (min, size) = Extent();
        return _unit == CoordinateUnit.Percent
            ? (min + (float)Position / 100 * size, (float)Thickness / 100 * size)
            : ((float)Position, (float)Thickness);
    }

    private void Center()
    {
        var (min, size) = Extent();
        Set(min + size / 2, size / 10);
    }

    /// <summary>Sets the slab (given in meters) in the display unit, and the slider's range with it.</summary>
    private void Set(float position, float thickness)
    {
        var (min, size) = Extent();
        bool percent = _unit == CoordinateUnit.Percent;
        _setting = true;
        (Minimum, Maximum) = percent ? (0, 100) : (Math.Round(min, 3), Math.Round(min + size, 3));
        if (Maximum < Minimum) Maximum = Minimum;
        Position = Math.Clamp(Math.Round(percent ? (size > 0 ? (position - min) / size * 100 : 50) : position, 3), Minimum, Maximum);
        Thickness = Math.Round(percent ? (size > 0 ? thickness / size * 100 : 10) : thickness, 3);
        _setting = false;
        Update();
    }

    private void Update()
    {
        if (_setting) return;
        if (!IsOn || _g is not { Count: > 0 } g)
        {
            (Inside, Plane) = (null, null);
        }
        else
        {
            bool percent = _unit == CoordinateUnit.Percent;
            var mask = new SliceMask((LightShow.Effects.Axis)(int)Axis, (float)(percent ? Position / 100 : Position), (float)(percent ? Thickness / 100 : Thickness), _unit);
            var inside = new bool[g.Count];
            for (int i = 0; i < inside.Length; i++) inside[i] = mask.Weight(g, i) > 0;
            var (position, thickness) = Meters();
            (Inside, Plane) = (inside, new SlicePlane(Axis, position, thickness));
        }
        Changed?.Invoke();
    }
}

/// <summary>The automatic check: one more camera stop from a new viewpoint, compared with where the stored positions say
/// every LED should appear (<see cref="Verifier"/>). Needs a 3D scan (its camera model); otherwise <see cref="Unavailable"/> says why not.</summary>
public sealed partial class VerificationViewModel : ObservableObject
{
    private static readonly TimeSpan CameraStartTimeout = TimeSpan.FromSeconds(10);
    private readonly ICameraSource? _camera;
    private readonly DeviceSession _session;
    private readonly OutputEngine _output;
    private readonly Action<Action> _post;
    private Installation? _inst;

    public VerificationViewModel(ICameraSource? camera, DeviceSession session, OutputEngine output, Action<Action>? post = null) =>
        (_camera, _session, _output, _post) = (camera, session, output, post ?? (a => Dispatcher.UIThread.Post(a)));

    /// <summary>Called with the LEDs a check found misplaced (indices into <see cref="Installation.Leds"/>).</summary>
    public Action<IReadOnlyList<int>>? Flag { get; set; }
    /// <summary>Called with the LED of the issue the user picked.</summary>
    public Action<int>? Select { get; set; }

    /// <summary>Why the check cannot run for this installation; null if it can.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAvailable))] public partial string? Unavailable { get; private set; } = "Pick an installation.";
    public bool IsAvailable => Unavailable == null;
    [ObservableProperty] public partial string Status { get; private set; } = "";
    /// <summary>An LED counts as misplaced when it is seen farther than this many pixels from where it should appear.</summary>
    [ObservableProperty] public partial double ThresholdPixels { get; set; } = 6;

    partial void OnThresholdPixelsChanged(double value)
    {
        if (!(value >= 1)) ThresholdPixels = 1; // comes back here
    }
    /// <summary>The camera a capture starts when none is running; the list is filled by the first capture.</summary>
    // ponytail: the camera is picked after the first try (listing cameras can hang on a stuck webcam, so it is not done
    // on entering the screen); share the scan screen's choice through the settings if that annoys.
    public ObservableCollection<string> Cameras { get; } = [];
    [ObservableProperty] public partial int CameraIndex { get; set; }
    /// <summary>The LEDs the last check found misplaced, worst first.</summary>
    [ObservableProperty] public partial IReadOnlyList<LedRow> Issues { get; private set; } = [];
    [ObservableProperty] public partial LedRow? SelectedIssue { get; set; }

    partial void OnSelectedIssueChanged(LedRow? value)
    {
        if (value != null) Select?.Invoke(value.Index);
    }

    public void SetInstallation(Installation? inst)
    {
        _inst = inst;
        (Issues, Status) = ([], "");
        // A capture under way belongs to the installation that was open. Cancel after the reset: whether its
        // "Cancelled" is written inline or later on another thread, it is then the last write, not wiped.
        CaptureCancelCommand.Execute(null);
        Unavailable = inst switch
        {
            null => "Pick an installation.",
            { Mode: ScanMode.Wall2D } => "Not available for a wall scan: it has one camera position and no camera model to check a second one against. Use the slice check.",
            { Calibration: null } or { Calibration.FocalPixels: <= 0 } => "Not available before a 3D scan: the check needs the camera facts the scan finds. Scan the installation first.",
            _ => null,
        };
    }

    /// <summary>Captures a stop on the real lights with the camera and checks it. The lights are off afterwards.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task Capture(CancellationToken ct)
    {
        if (_inst is not { } inst || Unavailable != null) return;
        try
        {
            if (_camera == null) throw new InvalidOperationException("This build has no camera support.");
            Status = "Connecting…";
            await _output.StopAsync(); // the capture sends its own frames
            using var lease = await _session.AcquireAsync("the verification", ct);
            var devices = await _session.ConnectAsync(inst, ct);

            bool started = !_camera.IsRunning;
            if (started)
            {
                Status = "Starting the camera…";
                if (Cameras.Count == 0)
                    foreach (string name in _camera.ListCameras()) Cameras.Add(name);
                if (Cameras.Count == 0) throw new InvalidOperationException("No camera found.");
                int index = Math.Clamp(CameraIndex, 0, Cameras.Count - 1);
                await _camera.EnsurePermissionAsync(ct); // the user may take longer over that than a camera gets to open
                try
                {
                    // On its own thread and with a time limit: a webcam that hangs while opening must not hang the screen.
                    await Task.Run(() => _camera.StartAsync(index, ct), ct).WaitAsync(CameraStartTimeout, ct);
                    await _camera.NextFrameAsync(ct).WaitAsync(CameraStartTimeout, ct);
                }
                catch (TimeoutException)
                {
                    _ = Task.Run(async () => { try { await _camera.StopAsync(); } catch (Exception) { /* it is stuck; nothing to free */ } }, CancellationToken.None);
                    throw new InvalidOperationException("The camera is not delivering frames. Unplug it and plug it in again (or pick another camera), then try again.");
                }
            }
            try
            {
                var stop = await new StopCaptureService().CaptureAsync(inst, devices, _camera, s => _post(() => Status = s), ct);
                if (_inst != inst) return; // another installation was opened meanwhile: this stop says nothing about it
                Check(stop.Observations);
                if (stop.Retake) Status += " The camera moved during the capture; hold it still and check again to be sure.";
            }
            finally
            {
                if (started)
                    try { await _camera.StopAsync().WaitAsync(CameraStartTimeout, CancellationToken.None); }
                    catch (Exception) { /* a camera that does not stop is not this check's failure */ }
            }
        }
        catch (OperationCanceledException) { Status = "Cancelled. The lights are off."; }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>Compares a stop with the stored positions, lists the LEDs seen elsewhere than expected and hands them to <see cref="Flag"/>.</summary>
    public void Check(StopObservations stop)
    {
        Issues = [];
        if (_inst is not { Calibration: { } cal } inst || Unavailable != null) return;
        // Another resolution of the same camera scales the focal length; another picture shape is another camera (or the
        // phone turned): its focal length is not known.
        double scale = (double)stop.Width / cal.ImageWidth;
        if (cal.ImageWidth <= 0 || Math.Abs(stop.Height - cal.ImageHeight * scale) > 2)
        {
            Status = $"The picture is {stop.Width} x {stop.Height}, the scan was made at {cal.ImageWidth} x {cal.ImageHeight}. Use the same camera, held the same way, as for the scan.";
            return;
        }
        int known = stop.ById.Keys.Count(id => id >= 0 && id < inst.Leds.Count && (inst.Leds[id].Confidence > 0 || inst.Leds[id].Status == LedStatus.Manual));
        if (known < 8)
        {
            Status = $"Only {known} LEDs with a known position were seen; the check needs at least 8. Move so that more of the lights are in the picture.";
            return;
        }

        var issues = Verifier.Verify(stop, inst.Leds, cal.FocalPixels * scale, ThresholdPixels * scale, cal.K1);
        var index = new Dictionary<LedRef, int>();
        for (int i = 0; i < inst.Leds.Count; i++) index[inst.Leds[i].Ref] = i;
        Issues = [.. issues.OrderByDescending(i => i.ErrorPx).Select(i => new LedRow(index[i.Led],
            double.IsFinite(i.ErrorPx) ? $"{CorrectionViewModel.LedName(inst, i.Led)}: {i.ErrorPx:0} px off" : $"{CorrectionViewModel.LedName(inst, i.Led)}: behind the camera"))];
        // ponytail: "nothing found" includes "the camera position could not be worked out" (Verifier does not tell them apart).
        Status = Issues.Count == 0
            ? $"{known} LEDs seen: none looks misplaced."
            : $"{known} LEDs seen: {Issues.Count} are not where the scan put them. They are marked uncertain.";
        if (Issues.Count > 0) Flag?.Invoke([.. Issues.Select(i => i.Index)]);
    }
}

/// <summary>Correcting a scan: the LEDs in 3D colored by status and in a list filtered by status; the selected one can be
/// dragged, nudged, interpolated from its neighbours on the string or marked correct (it becomes <see cref="LedStatus.Manual"/>),
/// with undo. With <see cref="OnLights"/> the selected LED blinks on the real lights and the slice check lights its slice.
/// LEDs the scan did not see can be looked for one by one (<see cref="FillGapsCommand"/>) or clicked in the camera
/// picture (<see cref="LocateCameraCommand"/>, <see cref="PlaceClickCommand"/>).
/// Changes are saved by <see cref="SaveCommand"/>, and on leaving the screen or changing the installation.</summary>
public sealed partial class CorrectionViewModel : PageViewModel, IInstallationPage
{
    private const double BlinkHz = 2, OutputFps = 10;
    private static readonly Show NoShow = new();

    private static readonly TimeSpan CameraStartTimeout = TimeSpan.FromSeconds(10);

    private readonly record struct Snapshot(int Index, Vector3 Position, LedStatus Status, float Confidence, int Observations);

    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly OutputEngine _output;
    private readonly DeviceSession _session;
    private readonly ICameraSource? _camera;
    private readonly Action<Action> _post;
    private readonly Dictionary<int, List<LedRay>> _rays = []; // lines of sight to LEDs, from gap passes and clicks
    private readonly Dictionary<int, LedRay> _clickedHere = []; // the line of sight of each LED clicked from where the camera stands now
    private CameraFix? _fix;
    private bool _startedCamera;
    private volatile bool _steady, _frozen;
    private int _previewPending, _freezeRun;
    private readonly Stack<Snapshot[]> _undo = new();
    private Installation? _inst;
    private string? _id;
    private LedGeometry? _geometry;
    private bool _syncingRows, _mine, _busy, _again;
    private bool _left; // the screen (or its step) was left and not entered again: nothing may light, however late it asks
    private volatile Rgb[]? _sliceFrame; // read by the output thread
    private volatile int _blink = -1;
    private Task _sync = Task.CompletedTask;

    public CorrectionViewModel(Workspace workspace, AppSettings settings, OutputEngine output, DeviceSession session, ICameraSource? camera = null,
        Action<Action>? post = null) : base("Correct")
    {
        (_workspace, _settings, _output, _session, _camera) = (workspace, settings, output, session, camera);
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        if (camera != null) camera.FrameArrived += OnFrame;
        Slice = new SliceCheckViewModel(settings);
        Slice.Changed += () =>
        {
            OnPropertyChanged(nameof(SliceSummary));
            _ = SyncOutputAsync();
        };
        Verification = new VerificationViewModel(camera, session, output, post)
        {
            Select = i => SelectedIndex = i,
            Flag = flagged => Apply(flagged, led => (led.Status, led.Confidence) = (LedStatus.Uncertain, Math.Min(led.Confidence, 0.4f))),
        };
        output.StatusChanged += () =>
        {
            // Stopped by someone else (another screen's output, the verification capture, an error): not ours any more.
            if (!_mine || _busy || output.Status != OutputStatus.Stopped) return;
            _mine = false;
            OnLights = false;
            Status = output.StatusText;
        };
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(AppSettings.DisplayUnit)) return;
            Step = DefaultStep;
            OnPropertyChanged(nameof(DisplayUnit));
            OnPropertyChanged(nameof(StepUnit));
            OnPropertyChanged(nameof(SelectedText));
        };
        Step = DefaultStep;
        Refresh();
    }

    public SliceCheckViewModel Slice { get; }
    public VerificationViewModel Verification { get; }

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }

    public IReadOnlyList<string> Filters { get; } = ["All", "Needs a look", .. Enum.GetValues<LedStatus>().Select(FilterText)];
    /// <summary>The status as the filter lists it: the word the rows use, capitalised ("Not seen").</summary>
    internal static string FilterText(LedStatus status) => char.ToUpperInvariant(StatusText(status)[0]) + StatusText(status)[1..];
    /// <summary>Which LEDs <see cref="Rows"/> lists: all, the uncertain and not seen ones, or one status.</summary>
    [ObservableProperty] public partial string Filter { get; set; } = "Needs a look";
    [ObservableProperty] public partial IReadOnlyList<LedRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial LedRow? SelectedRow { get; set; }
    /// <summary>The selected LED's place in the installation, -1 for none. The 3D view sets it on a tap.</summary>
    [ObservableProperty] public partial int SelectedIndex { get; set; } = -1;
    /// <summary>How many LEDs have which status.</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    /// <summary>How many LEDs are uncertain or interpolated (the "Needs a look" filter).</summary>
    [ObservableProperty] public partial int NeedsALook { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<Vector3>? Positions { get; private set; }
    /// <summary>One color per LED by status (<see cref="LedColors"/>).</summary>
    [ObservableProperty] public partial IReadOnlyList<Rgb>? Colors { get; private set; }
    public CoordinateUnit DisplayUnit => _settings.DisplayUnit;

    /// <summary>Blink the selected LED and light the slice on the real lights. Off at the start and after leaving the
    /// screen: the lights are only touched when the user asks.</summary>
    [ObservableProperty] public partial bool OnLights { get; set; }
    /// <summary>Brightness of the slice on the real lights, 0..1.</summary>
    [ObservableProperty] public partial double Brightness { get; set; } = 0.6;
    /// <summary>How far one nudge moves the LED, in the display unit (percent: of the installation's extent on that axis).</summary>
    [ObservableProperty] public partial double Step { get; set; }
    public string StepUnit => _settings.DisplayUnit == CoordinateUnit.Percent ? "%" : "m";
    private double DefaultStep => _settings.DisplayUnit == CoordinateUnit.Percent ? 1 : 0.02;
    /// <summary>One step of the nudge step up ("+") or down, not below zero.</summary>
    [RelayCommand]
    private void ChangeStep(string direction) => Step = Math.Round(Step + (direction == "+" ? 1 : -1) * (_settings.DisplayUnit == CoordinateUnit.Percent ? 1 : 0.01), 3);

    partial void OnStepChanged(double value)
    {
        if (!(value >= 0)) Step = 0; // comes back here
    }

    /// <summary>The Check step of the Scan screen shows (slice check, automatic check) in place of the Correct step
    /// (list, gaps, placing by camera). What belongs to the step that is left ends with it.</summary>
    [ObservableProperty] public partial bool IsCheckStep { get; set; }

    partial void OnIsCheckStepChanged(bool value)
    {
        if (value) return; // placing by camera and a gap pass end too: the Scan screen waits for StopPlacingCommand
        Slice.IsOn = false;
        Verification.CaptureCancelCommand.Execute(null);
    }

    /// <summary>There are corrections that are not saved yet.</summary>
    [ObservableProperty] public partial bool IsDirty { get; private set; }

    private bool HasSelection => _inst != null && SelectedIndex >= 0 && SelectedIndex < _inst.Leds.Count;

    /// <summary>The selected LED in words: where it is on the string, its status and its position in the display unit.</summary>
    public string SelectedText
    {
        get
        {
            if (!HasSelection || _geometry == null) return $"Tap an LED in the {(IsFlat ? "" : "3D ")}view or pick one from the list.";
            var led = _inst!.Leds[SelectedIndex];
            bool percent = _settings.DisplayUnit == CoordinateUnit.Percent;
            var p = percent ? Units.ToNormalized(led.Position, CoordinateUnit.Meters, _geometry) * 100 : led.Position;
            string f = percent ? "0.#" : "0.00";
            return string.Create(CultureInfo.CurrentCulture, $"{Label(_inst, led)} · x {p.X.ToString(f)} {StepUnit}, y {p.Y.ToString(f)} {StepUnit}, z {p.Z.ToString(f)} {StepUnit}");
        }
    }

    /// <summary>How many LEDs the slice lights.</summary>
    public string SliceSummary => Slice.Inside is { } inside ? $"{inside.Count(i => i)} LEDs in the slice." : "";

    /// <summary>"Tree string, LED 41 · uncertain, 30 % sure": which LED, what the scan made of it and how sure it is.</summary>
    private static string Label(Installation inst, Led led) =>
        $"{LedName(inst, led.Ref)} · {StatusText(led.Status)}, {led.Confidence * 100:0} % sure";

    internal static string StatusText(LedStatus status) => status switch
    {
        LedStatus.Measured => "measured",
        LedStatus.Uncertain => "uncertain",
        LedStatus.Interpolated => "not seen",
        _ => "by hand",
    };

    /// <summary>"Tree string, LED 41": the device by its name (cut to 40 characters; its id if the installation does not have it) and
    /// the LED counted from 1, as the lights are counted by the people who built them.</summary>
    internal static string LedName(Installation inst, LedRef led)
    {
        string name = inst.Devices.FirstOrDefault(d => d.Id == led.DeviceId)?.Name is { Length: > 0 } known ? known : led.DeviceId;
        return $"{NetText.OneLine(name, 40, "…")}, LED {led.LocalIndex + 1}";
    }

    public override void Entered()
    {
        _left = false;
        Refresh();
    }

    /// <summary>Reads the installations again (another screen may have scanned or renamed one).</summary>
    public void Refresh()
    {
        string? current = Selected?.Id;
        try
        {
            InstallationChoice.Reload(Installations, _workspace);
        }
        catch (Exception e) { Status = e.Message; }
        var now = InstallationChoice.Pick(Installations, _settings.LastInstallationId, current);
        bool same = Selected == now;
        Selected = now;
        if (same && !IsDirty) Load(); // it may have been scanned again on another screen
    }

    partial void OnSelectedChanged(InstallationChoice? value)
    {
        SaveIfDirty();
        Load();
    }

    private void Load()
    {
        OnLights = false; // what is lit belongs to the installation that was open
        _ = StopPlacing(); // also ends a gap pass
        _rays.Clear();
        _undo.Clear();
        (_inst, _id, IsDirty) = (null, null, false);
        SelectedIndex = -1;
        if (Selected is { } choice)
            try
            {
                (_inst, _id) = (_workspace.LoadInstallation(choice.Id), choice.Id);
                Status = _inst.Leds.All(l => l.Confidence == 0 && l.Status != LedStatus.Manual) ? "This installation is not scanned yet." : "";
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { Status = e.Message; }
        Verification.SetInstallation(_inst);
        OnPropertyChanged(nameof(IsTree));
        OnPropertyChanged(nameof(IsFlat));
        Display(rows: true);
    }

    /// <summary>Brings everything shown in line with the installation.</summary>
    /// <param name="rows">A status may have changed: build the list again too.</param>
    private void Display(bool rows)
    {
        var leds = _inst?.Leds ?? [];
        _geometry = _inst == null ? null : LedGeometry.From(_inst);
        Positions = [.. leds.Select(l => l.Position)];
        Slice.SetGeometry(_geometry);
        if (rows)
        {
            Colors = [.. leds.Select(l => LedColors.Of(l.Status))];
            Summary = leds.Count == 0 ? "" : $"{leds.Count} LEDs: " + string.Join(", ", leds.GroupBy(l => l.Status).OrderBy(g => g.Key).Select(g => $"{g.Count()} {StatusText(g.Key)}"));
            NeedsALook = leds.Count(l => l.Status is LedStatus.Uncertain or LedStatus.Interpolated);
            _syncingRows = true; // the list control clears its selection while its items are replaced
            Rows = [.. leds.Select((l, i) => (l, i)).Where(t => Filter switch
            {
                "All" => true,
                "Needs a look" => t.l.Status is LedStatus.Uncertain or LedStatus.Interpolated,
                _ => FilterText(t.l.Status) == Filter,
            }).Select(t => new LedRow(t.i, Label(_inst!, t.l)))];
            SelectedRow = Rows.FirstOrDefault(r => r.Index == SelectedIndex);
            _syncingRows = false;
        }
        OnPropertyChanged(nameof(SelectedText));
        OnPropertyChanged(nameof(SliceSummary));
        UndoCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnFilterChanged(string value) => Display(rows: true);

    partial void OnSelectedRowChanged(LedRow? value)
    {
        if (!_syncingRows && value != null) SelectedIndex = value.Index;
    }

    partial void OnSelectedIndexChanged(int value)
    {
        _syncingRows = true;
        SelectedRow = Rows.FirstOrDefault(r => r.Index == value);
        _syncingRows = false;
        OnPropertyChanged(nameof(SelectedText));
        foreach (var c in new IRelayCommand[] { NudgeCommand, InterpolateCommand, MarkCorrectCommand, DragCommand, PlaceClickCommand, PlaceByDepthCommand }) c.NotifyCanExecuteChanged();
        _ = SyncOutputAsync();
        if (Freeze) _ = RefreezeAsync();
    }

    partial void OnIsDirtyChanged(bool value) => SaveCommand.NotifyCanExecuteChanged();
    partial void OnOnLightsChanged(bool value) => _ = SyncOutputAsync();
    partial void OnBrightnessChanged(double value)
    {
        if (LightShow.App.Controls.NumberText.Clamp(value, 0.05, 1) is var inRange && inRange != value) Brightness = inRange; // comes back here
        else _ = SyncOutputAsync();
    }

    // ---- Corrections ----

    /// <summary>Changes these LEDs as one step that <see cref="UndoCommand"/> takes back.</summary>
    /// <param name="merge">Continue the last step instead (a drag in progress).</param>
    private void Apply(IReadOnlyList<int> indices, Action<Led> change, bool merge = false)
    {
        if (_inst is not { } inst || indices.Count == 0) return;
        if (!merge || _undo.Count == 0)
            _undo.Push([.. indices.Select(i => new Snapshot(i, inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence, inst.Leds[i].Observations))]);
        bool rows = false;
        foreach (int i in indices)
        {
            var before = (inst.Leds[i].Status, inst.Leds[i].Confidence);
            change(inst.Leds[i]);
            rows |= before != (inst.Leds[i].Status, inst.Leds[i].Confidence);
        }
        IsDirty = true;
        Display(rows);
    }

    /// <summary>Puts the selected LED somewhere by hand: from now on it is <see cref="LedStatus.Manual"/>.</summary>
    private void Correct(Func<Led, Vector3> position, bool merge = false) => Apply([SelectedIndex], led =>
        (led.Position, led.Status, led.Confidence) = (position(led), LedStatus.Manual, 1f), merge);

    /// <summary>Moves the selected LED one <see cref="Step"/> along an axis.</summary>
    /// <param name="direction">Axis and sign, e.g. "X+" or "z-".</param>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Nudge(string direction)
    {
        int axis = direction is { Length: 2 } ? "XYZ".IndexOf(char.ToUpperInvariant(direction[0])) : -1;
        if (axis < 0 || !double.IsFinite(Step) || _geometry == null) return;
        var unit = axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
        float meters = _settings.DisplayUnit == CoordinateUnit.Percent ? (float)Step / 100 * Vector3.Dot(_geometry.Max - _geometry.Min, unit) : (float)Step;
        Correct(led => led.Position + unit * (direction[1] == '-' ? -meters : meters));
    }

    /// <summary>The 3D view drags the selected LED in its screen plane; a whole drag is one undo step.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Drag(PointDrag drag) => Correct(led => led.Position + drag.Delta, merge: !drag.Start);

    /// <summary>Puts the selected LED on the line between the nearest measured or corrected LEDs before and after it on its string.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Interpolate()
    {
        if (Between(_inst!.Leds, SelectedIndex) is { } position) Correct(_ => position);
        else Status = "There is no measured or corrected LED on both sides of this one on its string. Drag or nudge it instead.";
    }

    /// <summary>Where Interpolate from neighbours would put the LED, or null without a Measured/Manual LED on both sides on its string.</summary>
    private static Vector3? Between(IReadOnlyList<Led> leds, int index)
    {
        var led = leds[index];
        Led? Nearest(int step)
        {
            for (int i = index + step; i >= 0 && i < leds.Count && leds[i].Ref.DeviceId == led.Ref.DeviceId; i += step)
                if (leds[i].Status is LedStatus.Measured or LedStatus.Manual) return leds[i];
            return null;
        }
        if (Nearest(-1) is not { } a || Nearest(1) is not { } b) return null;
        return Vector3.Lerp(a.Position, b.Position, (led.Ref.LocalIndex - a.Ref.LocalIndex) / (float)(b.Ref.LocalIndex - a.Ref.LocalIndex));
    }

    /// <summary>Puts every stray LED (uncertain or not seen, and far from its neighbours on the string) on the line
    /// between the nearest measured or corrected LEDs before and after it. They stay guesses
    /// (<see cref="LedStatus.Interpolated"/>, red in the list); one step for <see cref="UndoCommand"/>.</summary>
    [RelayCommand]
    private void PlaceStrays()
    {
        if (_inst is not { } inst) return;
        var leds = inst.Leds;
        int[] candidates = [.. Enumerable.Range(0, leds.Count).Where(i => leds[i].Status is LedStatus.Uncertain or LedStatus.Interpolated)];
        if (candidates.Length > 0 && !GapFillService.KnowsUsualDistance(leds))
        {
            Status = "Too few measured LEDs to find strays.";
            return;
        }
        // Each candidate alone against the measured LEDs around it: several strays in one wrong spot are near each
        // other, which says nothing about where they belong.
        // ponytail: one pass over the string per candidate; hand AwayFromNeighbours the usual distance if thousands of LEDs make that slow.
        int[] strays = [.. candidates.Where(c => GapFillService.AwayFromNeighbours(leds, [c], GapFill.NeighbourFitFactor, i => i == c ? leds[i].Position : null).Count > 0)];
        var to = strays.Select(i => (Index: i, Position: Between(leds, i))).Where(s => s.Position != null).ToDictionary(s => leds[s.Index], s => s.Position!.Value);
        Apply([.. strays.Where(i => to.ContainsKey(leds[i]))], led =>
            (led.Position, led.Status, led.Confidence) = (to[led], LedStatus.Interpolated, Math.Min(led.Confidence, 0.3f)));
        int left = strays.Length - to.Count;
        Status = strays.Length == 0 ? "No stray LEDs."
            : $"{to.Count} stray LEDs put between their neighbours." + (left > 0 ? $" {left} left: no measured LED on both sides." : "");
    }

    /// <summary>The selected LED is where it is shown.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void MarkCorrect() => Correct(led => led.Position);

    private bool CanUndo => _undo.Count > 0;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        var step = _undo.Pop();
        foreach (var s in step)
            (_inst!.Leds[s.Index].Position, _inst.Leds[s.Index].Status, _inst.Leds[s.Index].Confidence, _inst.Leds[s.Index].Observations) = (s.Position, s.Status, s.Confidence, s.Observations);
        IsDirty = true;
        Display(rows: true);
        SelectedIndex = step[0].Index;
    }

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Save() => SaveIfDirty();

    /// <summary>The corrections made so far, when the app may end without leaving the screen.</summary>
    public override void SaveNow() => SaveIfDirty();

    private void SaveIfDirty()
    {
        if (!IsDirty || _inst == null || _id == null) return;
        try
        {
            if (!_workspace.InstallationIds().Contains(_id))
            {
                // Deleted meanwhile: saving would bring it back. The corrections stay (the file may only be away for
                // a moment); whoever deleted it for good reads the list again, which lets go of them.
                Status = "Not saved: the installation file is gone.";
                return;
            }
            _workspace.SaveInstallation(_id, _inst);
            IsDirty = false;
            Status = "Saved.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = $"Not saved: {e.Message}"; }
    }

    // ---- Gaps: LEDs the scan did not see ----

    /// <summary>The knobs of a gap pass (tests shorten its waits).</summary>
    public GapFillService GapFill { get; init; } = new();

    /// <summary>A tree: placing by camera needs the LED clicked from two sides (or <see cref="PlaceByDepthCommand"/>).</summary>
    public bool IsTree => _inst?.Mode == ScanMode.Tree3D;
    /// <summary>The installation is a wall: the view shows it straight on.</summary>
    public bool IsFlat => _inst?.Mode == ScanMode.Wall2D;
    /// <summary>The camera picture to click the selected LED in, while <see cref="IsPlacing"/>.</summary>
    [ObservableProperty] public partial GrayImage? CameraImage { get; private set; }
    /// <summary>The camera's place is known (<see cref="LocateCameraCommand"/>): a click in <see cref="CameraImage"/> places the selected LED.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlaceClickCommand), nameof(PlaceByDepthCommand))]
    public partial bool IsPlacing { get; private set; }
    /// <summary>Show one picture with the selected LED lit instead of the live picture with the LED blinking.</summary>
    [ObservableProperty] public partial bool Freeze { get; set; }

    private bool CanPlace => IsPlacing && HasSelection;

    private void OnFrame(GrayImage frame)
    {
        if (!IsPlacing || _frozen) return;
        // Drop frames while the UI is still busy with the last one.
        if (Interlocked.Exchange(ref _previewPending, 1) == 0)
            _post(() => { if (IsPlacing && !_frozen) CameraImage = frame; _previewPending = 0; });
    }

    /// <summary>Stops whatever lights the string from this screen and hands the lights to <paramref name="what"/>.</summary>
    private async Task<(IDisposable Lease, IReadOnlyDictionary<string, ILightDevice> Devices)> TakeLightsAsync(Installation inst, string what, CancellationToken ct)
    {
        OnLights = false;
        await SyncOutputAsync();
        Status = "Connecting…";
        await _output.StopAsync();
        var lease = await _session.AcquireAsync(what, ct);
        try { return (lease, await _session.ConnectAsync(inst, ct)); }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private async Task StopCameraAsync()
    {
        if (!_startedCamera || _camera == null) return;
        _startedCamera = false;
        try { await _camera.StopAsync().WaitAsync(CameraStartTimeout, CancellationToken.None); }
        catch (Exception) { /* a camera that does not stop is not this screen's failure */ }
    }

    /// <summary>Lights every LED without a measured position alone and looks for it in the camera picture
    /// (<see cref="GapFillService"/>). What is found is one step for <see cref="UndoCommand"/>. The lights are off afterwards.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task FillGaps(CancellationToken ct)
    {
        if (_inst is not { } inst) return;
        try
        {
            if (GapFillService.Gaps(inst.Leds).Count == 0)
            {
                Status = "Every LED has a measured position: there are no gaps to fill.";
                return;
            }
            // The pass takes the lights and works out the camera's place itself: placing by camera ends (the camera
            // stays on for the pass), and a search for the camera that is under way ends first.
            EndPlacing();
            LocateCameraCancelCommand.Execute(null);
            await (LocateCameraCommand.ExecutionTask ?? Task.CompletedTask);
            var (lease, devices) = await TakeLightsAsync(inst, "filling the gaps", ct);
            using var _ = lease;
            bool started = await GapFillService.StartCameraAsync(_camera, Verification.Cameras, Verification.CameraIndex, CameraStartTimeout, ct);
            _startedCamera |= started;
            try
            {
                var result = await GapFill.FillAsync(inst, devices, _camera!, _rays, s => _post(() => Status = s), ct);
                if (_inst != inst) return; // another installation was opened meanwhile
                var found = result.Placed.ToDictionary(p => inst.Leds[p.Key], p => p.Value);
                Apply([.. result.Placed.Keys], led => GapFillService.Apply(led, found[led]));
                Status = result.Summary + (result.Placed.Count > 0 ? " Undo takes it back; save to keep it." : "");
            }
            finally
            {
                if (!IsPlacing) await StopCameraAsync();
            }
        }
        catch (OperationCanceledException) { Status = "Cancelled. The lights are off."; }
        catch (Exception e) { Status = e.Message; }
        finally { SayIfLightsMayBeOn(); }
    }

    /// <summary>Adds to the status that a pass could not switch the lights off, if so.</summary>
    private void SayIfLightsMayBeOn()
    {
        if (GapFill.TakeOffWarning() is { Length: > 0 } warning) Status = Status.Replace(" The lights are off.", "") + warning;
    }

    /// <summary>Works out where the camera stands (by flashing known LEDs) and shows its picture: from then on the
    /// selected LED blinks and a click on it in the picture places it. Again after the camera was moved.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task LocateCamera(CancellationToken ct)
    {
        if (_inst is not { } inst) return;
        // Where the camera stood is not where it stands now: until it is found again no click is placed, also if
        // finding it fails. The camera keeps running.
        (IsPlacing, _fix, CameraImage) = (false, null, null);
        _clickedHere.Clear();
        FillGapsCancelCommand.Execute(null); // one pass at a time
        await (FillGapsCommand.ExecutionTask ?? Task.CompletedTask);
        try
        {
            CameraFix fix;
            var (lease, devices) = await TakeLightsAsync(inst, "placing by camera", ct);
            using (lease)
            {
                _startedCamera |= await GapFillService.StartCameraAsync(_camera, Verification.Cameras, Verification.CameraIndex, CameraStartTimeout, ct);
                fix = await GapFill.LocateAsync(inst, devices, _camera!, s => _post(() => Status = s), ct);
            }
            ct.ThrowIfCancellationRequested(); // cancelled in the moment it was done (the screen was left): no placing
            if (_inst != inst) return;
            (_fix, IsPlacing) = (fix, true);
            if (!HasSelection) SelectNextGap(-1);
            OnLights = true; // the selected LED blinks
            await SyncOutputAsync();
            _ = RefreezeAsync(); // a picture frozen before shows where the camera stood then
            if (OnLights) Status = "Click the blinking LED in the camera picture. Keep the camera where it is.";
        }
        catch (OperationCanceledException) { Status = "Cancelled. The lights are off."; }
        catch (Exception e) { Status = e.Message; }
        finally
        {
            SayIfLightsMayBeOn();
            if (!IsPlacing) await StopCameraAsync();
        }
    }

    private void EndPlacing()
    {
        (IsPlacing, _fix, CameraImage, Freeze) = (false, null, null, false);
        _clickedHere.Clear();
    }

    /// <summary>Ends placing by camera and a pass that is under way (which switches the lights off as it ends), then
    /// frees the camera. Never throws.</summary>
    [RelayCommand]
    private async Task StopPlacing()
    {
        LocateCameraCancelCommand.Execute(null);
        FillGapsCancelCommand.Execute(null);
        EndPlacing();
        await (LocateCameraCommand.ExecutionTask ?? Task.CompletedTask); // neither faults
        await (FillGapsCommand.ExecutionTask ?? Task.CompletedTask);
        if (!IsPlacing) await StopCameraAsync(); // not if placing was started again meanwhile
    }

    partial void OnFreezeChanged(bool value) => _ = RefreezeAsync();

    /// <summary>Frozen: lights the selected LED without blinking and holds the first picture that shows it.</summary>
    private async Task RefreezeAsync()
    {
        (_steady, _frozen) = (Freeze, false);
        int run = ++_freezeRun;
        if (!Freeze || !IsPlacing || _camera is not { IsRunning: true } camera) return;
        try
        {
            var frame = await StopCaptureService.AfterHold(camera, GapFill.Hold, CancellationToken.None);
            if (run != _freezeRun || !IsPlacing) return;
            _frozen = true;
            _post(() => CameraImage = frame);
        }
        catch (Exception e) { Status = e.Message; }
    }

    /// <summary>The user clicked the selected LED in the camera picture. Wall: that is its place. Tree: its place is
    /// where this line of sight crosses one from another camera position (an earlier click, or a gap pass); until
    /// there is one the click is only kept. A placed LED is <see cref="LedStatus.Manual"/>.</summary>
    /// <param name="pixel">In the camera picture.</param>
    [RelayCommand(CanExecute = nameof(CanPlace))]
    private void PlaceClick(Vector2 pixel)
    {
        if (_fix is not { } fix || _inst is not { } inst) return;
        int index = SelectedIndex;
        if (!_rays.TryGetValue(index, out var lines)) _rays[index] = lines = [];
        var line = fix.Ray(pixel);
        // Clicked again from the same place: the new click counts instead of that one (not of a gap pass's line).
        if (_clickedHere.TryGetValue(index, out var before) && lines.IndexOf(before) is >= 0 and var at) lines[at] = line;
        else lines.Add(line);
        _clickedHere[index] = line;
        if (LedPlacer.Place(inst.Leds, index, lines, fix.IsWall) is (var position, true))
        {
            Correct(_ => position);
            if (!fix.IsWall && GapFillService.AwayFromNeighbours(inst.Leds, [index], GapFill.NeighbourFitFactor).Count > 0)
                Status = "Placed, but far from its neighbours on the string: was it this LED that was clicked, from both sides? Undo takes it back.";
            else
            {
                Status = "Placed.";
                SelectNextGap(index);
            }
        }
        else if (LedPlacer.Disagree(lines))
        {
            // Which of them was off is not known: only this click is kept, so that the next one from another side starts afresh.
            lines.RemoveAll(l => l != line);
            Status = $"The clicks do not agree: the lines of sight miss each other by more than {LedPlacer.AgreeMeters * 200:0} cm, so they were not all on this LED. " +
                     "The earlier ones are forgotten. Move the camera to another side, find the camera again and click the LED once more.";
        }
        else
            Status = (lines.Count > 1 ? "The clicks are from nearly the same side. " : "Noted. ") +
                     "Move the camera to another side, find the camera again and click the LED once more — or place it roughly from this one click with the neighbours' distance.";
    }

    /// <summary>Tree: puts the selected LED on the line of sight of its last click, as far out as its string
    /// neighbours. A guess: the LED is <see cref="LedStatus.Uncertain"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanPlace))]
    private void PlaceByDepth()
    {
        if (!_rays.TryGetValue(SelectedIndex, out var lines) || lines.Count == 0)
            Status = "Click the LED in the camera picture first.";
        else if (LedPlacer.Place(_inst!.Leds, SelectedIndex, [_clickedHere.TryGetValue(SelectedIndex, out var click) ? click : lines[^1]], wall: false) is not var (position, _))
            Status = "There is no measured LED on this one's string to take the distance from.";
        else
        {
            Apply([SelectedIndex], led => (led.Position, led.Status, led.Confidence) = (position, LedStatus.Uncertain, 0.4f));
            Status = "Placed roughly (uncertain).";
        }
    }

    /// <summary>Selects the next LED without a measured position after <paramref name="index"/> (or the first), if there is one.</summary>
    private void SelectNextGap(int index)
    {
        var gaps = GapFillService.Gaps(_inst!.Leds);
        if (gaps.Count > 0) SelectedIndex = gaps.FirstOrDefault(g => g > index, gaps[0]);
    }

    // ---- Real lights ----

    /// <summary>Starts, updates or stops the output so that the lights show what the screen asks for. Never throws.</summary>
    /// <returns>Completes when the lights show it (also for a call that found a pass already running).</returns>
    private Task SyncOutputAsync()
    {
        if (_busy) { _again = true; return _sync; } // the running pass goes round once more
        return _sync = SyncOutputCoreAsync();
    }

    private async Task SyncOutputCoreAsync()
    {
        _busy = true;
        try
        {
            do
            {
                _again = false;
                if (_left) OnLights = false; // asked for after the screen was left: the switch does not stay on for the next visit
                _sliceFrame = OnLights ? Slice.Frame((float)Math.Clamp(Brightness, 0.02, 1)) : null;
                _blink = OnLights && HasSelection ? SelectedIndex : -1;
                bool want = !_left && _inst != null && (_sliceFrame != null || _blink >= 0);
                if (want && !_mine)
                {
                    try
                    {
                        // Full frames only: a blink's dark half is a uniform frame, and switching the controller to its
                        // solid-color path and back twice a second is slower than the blink.
                        var inst = new Installation { Devices = [.. _inst!.Devices.Select(d => d with { Output = OutputMode.FramesOnly })], Leds = _inst.Leds };
                        await _output.StartAsync(inst, NoShow, OutputFps, owner: "the Scan screen");
                        var buffer = new Rgb[inst.Leds.Count];
                        _output.PlayFrames(t =>
                        {
                            if (_sliceFrame is { } slice && slice.Length == buffer.Length) slice.CopyTo(buffer, 0);
                            else Array.Clear(buffer);
                            if (_blink is >= 0 and var blink && blink < buffer.Length) buffer[blink] = _steady || t * BlinkHz % 1 < 0.5 ? Rgb.White : Rgb.Black;
                            return buffer;
                        });
                        _mine = true;
                        Status = "On the lights.";
                    }
                    catch (OperationCanceledException) { OnLights = false; } // stopped meanwhile: nothing to report
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        OnLights = false;
                        Status = $"The lights could not be reached: {e.Message}";
                    }
                }
                else if (!want && _mine)
                {
                    _mine = false;
                    await _output.StopAsync();
                    Status = "The lights are off.";
                }
            } while (_again);
        }
        finally { _busy = false; }
    }

    public override async Task LeaveAsync()
    {
        _left = true; // first: whatever ends late from here on lights nothing
        try
        {
            Verification.CaptureCancelCommand.Execute(null);
            SaveIfDirty(); // first: switching the lights off can take seconds, and the app may be closing
            OnLights = false;
            if (_busy && !_mine) await _output.StopAsync(); // its own start is still connecting: cancel it, or it lights up after the leave
            await StopPlacing(); // waits for a pass to end: then its lights are off and the camera is free
            await (Verification.CaptureCommand.ExecutionTask ?? Task.CompletedTask);
            SaveIfDirty(); // what a pass still placed
            await SyncOutputAsync();
        }
        catch (Exception) { /* the shell does not wait for this and must not see it fail */ }
    }
}
