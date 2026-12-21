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
    partial void OnPositionChanged(double value) => Update();
    partial void OnThicknessChanged(double value) => Update();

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
        CaptureCancelCommand.Execute(null); // a capture under way belongs to the installation that was open
        _inst = inst;
        (Issues, Status) = ([], "");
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
            var devices = new Dictionary<string, ILightDevice>();
            foreach (var info in inst.Devices)
            {
                bool stale = _session.Find(info.Id) != null;
                var device = await _session.ConnectAsync(info.Driver, info.Address, info.Id, ct: ct);
                if (stale) await _session.ReconnectAsync(info.Id, 1, ct); // its login may have run out or been taken
                if (device.PixelCount != info.PixelCount)
                    throw new InvalidOperationException($"'{info.Name}' reports {device.PixelCount} LEDs, the installation expects {info.PixelCount}.");
                devices[info.Id] = device;
            }

            bool started = !_camera.IsRunning;
            if (started)
            {
                Status = "Starting the camera…";
                if (Cameras.Count == 0)
                    foreach (string name in _camera.ListCameras()) Cameras.Add(name);
                if (Cameras.Count == 0) throw new InvalidOperationException("No camera found.");
                int index = Math.Clamp(CameraIndex, 0, Cameras.Count - 1);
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
            double.IsFinite(i.ErrorPx) ? $"{i.Led.DeviceId} #{i.Led.LocalIndex}: {i.ErrorPx:0} px off" : $"{i.Led.DeviceId} #{i.Led.LocalIndex}: behind the camera"))];
        // ponytail: "nothing found" includes "the camera position could not be worked out" (Verifier does not tell them apart).
        Status = Issues.Count == 0
            ? $"{known} LEDs seen: none looks misplaced."
            : $"{known} LEDs seen: {Issues.Count} are not where the scan put them. They are marked Uncertain.";
        if (Issues.Count > 0) Flag?.Invoke([.. Issues.Select(i => i.Index)]);
    }
}

/// <summary>Correcting a scan: the LEDs in 3D colored by status and in a list filtered by status; the selected one can be
/// dragged, nudged, interpolated from its neighbours on the string or marked correct (it becomes <see cref="LedStatus.Manual"/>),
/// with undo. With <see cref="OnLights"/> the selected LED blinks on the real lights and the slice check lights its slice.
/// Changes are saved by <see cref="SaveCommand"/>, and on leaving the screen or changing the installation.</summary>
public sealed partial class CorrectionViewModel : PageViewModel
{
    private const double BlinkHz = 2, OutputFps = 10;
    private static readonly Show NoShow = new();
    private static readonly Rgb[] StatusColors = [new(0.25f, 0.8f, 0.35f), new(1f, 0.4f, 0.1f), new(1f, 0.85f, 0.2f), new(0.3f, 0.6f, 1f)];

    private readonly record struct Snapshot(int Index, Vector3 Position, LedStatus Status, float Confidence);

    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly OutputEngine _output;
    private readonly Stack<Snapshot[]> _undo = new();
    private Installation? _inst;
    private string? _id;
    private LedGeometry? _geometry;
    private bool _syncingRows, _mine, _busy, _again;
    private volatile Rgb[]? _sliceFrame; // read by the output thread
    private volatile int _blink = -1;
    private Task _sync = Task.CompletedTask;

    public CorrectionViewModel(Workspace workspace, AppSettings settings, OutputEngine output, DeviceSession session, ICameraSource? camera = null,
        Action<Action>? post = null) : base("Correct")
    {
        (_workspace, _settings, _output) = (workspace, settings, output);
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

    public IReadOnlyList<string> Filters { get; } = ["All", "Needs a look", .. Enum.GetNames<LedStatus>()];
    /// <summary>Which LEDs <see cref="Rows"/> lists: all, the uncertain and interpolated ones, or one status.</summary>
    [ObservableProperty] public partial string Filter { get; set; } = "Needs a look";
    [ObservableProperty] public partial IReadOnlyList<LedRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial LedRow? SelectedRow { get; set; }
    /// <summary>The selected LED's place in the installation, -1 for none. The 3D view sets it on a tap.</summary>
    [ObservableProperty] public partial int SelectedIndex { get; set; } = -1;
    /// <summary>How many LEDs have which status.</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<Vector3>? Positions { get; private set; }
    /// <summary>One color per LED by status: green measured, orange uncertain, yellow interpolated, blue manual.</summary>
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
    /// <summary>There are corrections that are not saved yet.</summary>
    [ObservableProperty] public partial bool IsDirty { get; private set; }

    private bool HasSelection => _inst != null && SelectedIndex >= 0 && SelectedIndex < _inst.Leds.Count;

    /// <summary>The selected LED in words: where it is on the string, its status and its position in the display unit.</summary>
    public string SelectedText
    {
        get
        {
            if (!HasSelection || _geometry == null) return "Tap an LED in the 3D view or pick one from the list.";
            var led = _inst!.Leds[SelectedIndex];
            bool percent = _settings.DisplayUnit == CoordinateUnit.Percent;
            var p = percent ? Units.ToNormalized(led.Position, CoordinateUnit.Meters, _geometry) * 100 : led.Position;
            string f = percent ? "0.#" : "0.00";
            return string.Create(CultureInfo.CurrentCulture, $"{Label(led)} · x {p.X.ToString(f)} {StepUnit}, y {p.Y.ToString(f)} {StepUnit}, z {p.Z.ToString(f)} {StepUnit}");
        }
    }

    /// <summary>How many LEDs the slice lights.</summary>
    public string SliceSummary => Slice.Inside is { } inside ? $"{inside.Count(i => i)} LEDs in the slice." : "";

    private static string Label(Led led) => $"{led.Ref.DeviceId} #{led.Ref.LocalIndex} · {led.Status} ({led.Confidence:P0})";

    public override void Entered() => Refresh();

    /// <summary>Reads the installations again (another screen may have scanned or renamed one).</summary>
    public void Refresh()
    {
        string? keep = Selected?.Id ?? _settings.LastInstallationId;
        Installations.Clear();
        try
        {
            foreach (var c in InstallationChoice.Load(_workspace)) Installations.Add(c);
        }
        catch (Exception e) { Status = e.Message; }
        var now = Installations.FirstOrDefault(i => i.Id == keep) ?? Installations.FirstOrDefault();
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
            Colors = [.. leds.Select(l => StatusColors[(int)l.Status])];
            Summary = leds.Count == 0 ? "" : $"{leds.Count} LEDs: " + string.Join(", ", leds.GroupBy(l => l.Status).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}"));
            _syncingRows = true; // the list control clears its selection while its items are replaced
            Rows = [.. leds.Select((l, i) => (l, i)).Where(t => Filter switch
            {
                "All" => true,
                "Needs a look" => t.l.Status is LedStatus.Uncertain or LedStatus.Interpolated,
                _ => t.l.Status.ToString() == Filter,
            }).Select(t => new LedRow(t.i, Label(t.l)))];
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
        foreach (var c in new IRelayCommand[] { NudgeCommand, InterpolateCommand, MarkCorrectCommand, DragCommand }) c.NotifyCanExecuteChanged();
        _ = SyncOutputAsync();
    }

    partial void OnIsDirtyChanged(bool value) => SaveCommand.NotifyCanExecuteChanged();
    partial void OnOnLightsChanged(bool value) => _ = SyncOutputAsync();
    partial void OnBrightnessChanged(double value) => _ = SyncOutputAsync();

    // ---- Corrections ----

    /// <summary>Changes these LEDs as one step that <see cref="UndoCommand"/> takes back.</summary>
    /// <param name="merge">Continue the last step instead (a drag in progress).</param>
    private void Apply(IReadOnlyList<int> indices, Action<Led> change, bool merge = false)
    {
        if (_inst is not { } inst || indices.Count == 0) return;
        if (!merge || _undo.Count == 0)
            _undo.Push([.. indices.Select(i => new Snapshot(i, inst.Leds[i].Position, inst.Leds[i].Status, inst.Leds[i].Confidence))]);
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
        var leds = _inst!.Leds;
        var led = leds[SelectedIndex];
        Led? Nearest(int step)
        {
            for (int i = SelectedIndex + step; i >= 0 && i < leds.Count && leds[i].Ref.DeviceId == led.Ref.DeviceId; i += step)
                if (leds[i].Status is LedStatus.Measured or LedStatus.Manual) return leds[i];
            return null;
        }
        if (Nearest(-1) is not { } a || Nearest(1) is not { } b)
        {
            Status = "There is no measured or corrected LED on both sides of this one on its string. Drag or nudge it instead.";
            return;
        }
        float t = (led.Ref.LocalIndex - a.Ref.LocalIndex) / (float)(b.Ref.LocalIndex - a.Ref.LocalIndex);
        Correct(_ => Vector3.Lerp(a.Position, b.Position, t));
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
            (_inst!.Leds[s.Index].Position, _inst.Leds[s.Index].Status, _inst.Leds[s.Index].Confidence) = (s.Position, s.Status, s.Confidence);
        IsDirty = true;
        Display(rows: true);
        SelectedIndex = step[0].Index;
    }

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Save() => SaveIfDirty();

    private void SaveIfDirty()
    {
        if (!IsDirty || _inst == null || _id == null) return;
        try
        {
            _workspace.SaveInstallation(_id, _inst);
            IsDirty = false;
            Status = "Saved.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status = $"Not saved: {e.Message}"; }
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
                _sliceFrame = OnLights ? Slice.Frame((float)Math.Clamp(Brightness, 0.02, 1)) : null;
                _blink = OnLights && HasSelection ? SelectedIndex : -1;
                bool want = _inst != null && (_sliceFrame != null || _blink >= 0);
                if (want && !_mine)
                {
                    try
                    {
                        // Full frames only: a blink's dark half is a uniform frame, and switching the controller to its
                        // solid-color path and back twice a second is slower than the blink.
                        var inst = new Installation { Devices = [.. _inst!.Devices.Select(d => d with { Output = OutputMode.FramesOnly })], Leds = _inst.Leds };
                        await _output.StartAsync(inst, NoShow, OutputFps);
                        var buffer = new Rgb[inst.Leds.Count];
                        _output.PlayFrames(t =>
                        {
                            if (_sliceFrame is { } slice && slice.Length == buffer.Length) slice.CopyTo(buffer, 0);
                            else Array.Clear(buffer);
                            if (_blink is >= 0 and var blink && blink < buffer.Length) buffer[blink] = t * BlinkHz % 1 < 0.5 ? Rgb.White : Rgb.Black;
                            return buffer;
                        });
                        _mine = true;
                        Status = "On the lights.";
                    }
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
        try
        {
            Verification.CaptureCancelCommand.Execute(null);
            SaveIfDirty(); // first: switching the lights off can take seconds, and the app may be closing
            OnLights = false;
            await SyncOutputAsync();
        }
        catch (Exception) { /* the shell does not wait for this and must not see it fail */ }
    }
}
