using System.Collections.ObjectModel;
using System.Numerics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Platform;
using LightShow.App.ViewModels;
using LightShow.Core;
using LightShow.Scanning;

namespace LightShow.App.Pages;

/// <summary>The quick wall (2D) scan: pick or create an installation, point the camera, press Scan.
/// Nothing lights up before Scan is pressed; no error leaves this class, they end up in <see cref="Status"/>.</summary>
public sealed partial class ScanViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly ICameraSource? _camera;
    private readonly DeviceAccess _access;
    private readonly Action<Action> _post;
    private int _previewPending;

    /// <summary>How long the camera gets to adjust: after Scan had to start it, and to the lit string before the first picture.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <param name="camera">Null on a platform without a camera service.</param>
    /// <param name="post">Runs an action on the UI thread; tests pass a direct call.</param>
    public ScanViewModel(Workspace workspace, AppSettings settings, ICameraSource? camera, DeviceAccess? access = null, Action<Action>? post = null)
        : base("Scan")
    {
        _workspace = workspace;
        _settings = settings;
        _camera = camera;
        _access = access ?? new DeviceAccess();
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        if (camera != null)
            camera.FrameArrived += frame =>
            {
                // Drop frames while the UI is still busy with the last one.
                if (Interlocked.Exchange(ref _previewPending, 1) == 0)
                    _post(() => { Preview = frame; _previewPending = 0; });
            };
        Refresh();
    }

    public ObservableCollection<InstallationChoice> Installations { get; } = [];
    [ObservableProperty] public partial InstallationChoice? Selected { get; set; }

    /// <summary>IP address of a device to make a new installation from.</summary>
    [ObservableProperty] public partial string Address { get; set; } = "192.168.178.52";
    public ObservableCollection<string> Found { get; } = [];

    /// <summary>Width of the lit area in meters; the scan is scaled to it.</summary>
    [ObservableProperty] public partial double WallWidth { get; set; } = 1.0;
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
    /// <summary>False if the running camera's exposure cannot be set.</summary>
    [ObservableProperty] public partial bool CanSetExposure { get; private set; } = true;

    partial void OnManualExposureChanged(bool value) => ApplyExposure();
    partial void OnExposureChanged(double value) => ApplyExposure();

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

    /// <summary>Save the captured frames and decoder statistics of each scan to <c>scan-debug/</c> in the workspace.</summary>
    [ObservableProperty] public partial bool SaveDebugFrames { get; set; }

    public ObservableCollection<string> Cameras { get; } = [];
    [ObservableProperty] public partial int CameraIndex { get; set; }
    [ObservableProperty] public partial GrayImage? Preview { get; private set; }

    [ObservableProperty] public partial string Status { get; private set; } = "Pick an installation, start the camera, then press Scan.";
    [ObservableProperty] public partial IReadOnlyList<Vector3>? Positions { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<Rgb>? Colors { get; private set; }

    /// <summary>Reads the installation list again, keeping the selection (or taking the one that was open last).</summary>
    [RelayCommand]
    public void Refresh()
    {
        string? keep = Selected?.Id ?? _settings.LastInstallationId;
        Installations.Clear();
        try
        {
            foreach (var c in InstallationChoice.Load(_workspace)) Installations.Add(c);
        }
        catch (Exception e) { Status = e.Message; }
        Selected = Installations.FirstOrDefault(i => i.Id == keep) ?? Installations.FirstOrDefault();
    }

    partial void OnSelectedChanged(InstallationChoice? value)
    {
        if (value == null) return;
        try { Show(_workspace.LoadInstallation(value.Id)); }
        catch (Exception e) { Status = e.Message; }
    }

    public override void Entered() => Refresh();

    /// <summary>Leaving the screen cancels a running scan (which switches the lights off) and frees the camera.</summary>
    public override async Task LeaveAsync()
    {
        ScanCancelCommand.Execute(null);
        await (ScanCommand.ExecutionTask ?? Task.CompletedTask); // never faults; the lights are off when it ends
        try { if (_camera != null) await _camera.StopAsync(); }
        catch (Exception e) { _post(() => Status = e.Message); }
    }

    private void Show(Installation inst)
    {
        Positions = [.. inst.Leds.Select(l => l.Position)];
        Colors = [.. inst.Leds.Select(l => l.Status switch
        {
            LedStatus.Measured or LedStatus.Manual => new Rgb(0.2f, 1f, 0.3f),
            LedStatus.Uncertain => new Rgb(1f, 0.6f, 0f),
            _ => new Rgb(1f, 0.15f, 0.15f),
        })];
    }

    [RelayCommand]
    private Task Discover() => Guarded(async () =>
    {
        Status = "Searching for devices…";
        var found = await _access.DiscoverAsync(TimeSpan.FromSeconds(3));
        Found.Clear();
        foreach (string a in found) Found.Add(a);
        Status = found.Count == 0 ? "No device answered. Type its IP address instead." : $"Found {found.Count} device(s).";
        if (found.Count > 0) Address = found[0];
    });

    /// <summary>Asks the device at <see cref="Address"/> what it is (without lighting it), adds it to the device list and
    /// makes an unscanned installation with just this device.</summary>
    [RelayCommand]
    private Task AddDevice() => Guarded(async () =>
    {
        Status = $"Asking {Address}…";
        var info = await _access.ProbeAsync(Address.Trim());
        var registry = _workspace.LoadRegistry();
        registry.AddOrUpdate(info);
        _workspace.SaveRegistry(registry);
        var inst = Installation.CreateUnscanned([info]);
        inst.Name = string.IsNullOrWhiteSpace(info.Name) ? info.Address : info.Name;
        inst.Mode = ScanMode.Wall2D;
        string id = Guid.NewGuid().ToString("N");
        _workspace.SaveInstallation(id, inst);
        Refresh();
        Selected = Installations.FirstOrDefault(i => i.Id == id);
        Status = $"Added '{inst.Name}': {info.PixelCount} LEDs ({info.Format}).";
    });

    [RelayCommand]
    private Task StartCamera() => Guarded(async () =>
    {
        await EnsureCameraAsync(restart: true);
        Status = "Camera running. Aim it so all lights are in the picture, then keep it still.";
    });

    private async Task EnsureCameraAsync(bool restart)
    {
        if (_camera == null) throw new InvalidOperationException("This build has no camera support.");
        if (Cameras.Count == 0)
        {
            foreach (string name in _camera.ListCameras()) Cameras.Add(name);
            if (Cameras.Count == 0) throw new InvalidOperationException("No camera found.");
            if (CameraIndex < 0 || CameraIndex >= Cameras.Count) CameraIndex = 0;
        }
        if (!restart && _camera.IsRunning) return;
        await _camera.StartAsync(Math.Clamp(CameraIndex, 0, Cameras.Count - 1));
        ApplyExposure();
        if (!restart) await Task.Delay(SettleTime); // started by Scan itself: let the exposure settle before the first picture
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private Task Scan(CancellationToken ct) => Guarded(async () =>
    {
        if (Selected is not { } choice) throw new InvalidOperationException("Pick an installation first, or add a device to create one.");
        var inst = _workspace.LoadInstallation(choice.Id);
        await EnsureCameraAsync(restart: false);
        var stop = await QuickScan.ScanWallAsync(inst, _access, _camera!, (float)WallWidth,
            new StopCaptureService { Warmup = SettleTime, WaitForChange = WaitForChange, Hold = TimeSpan.FromMilliseconds(Math.Max(0, HoldMs)), Brightness = (float)Brightness },
            s => _post(() => Status = s), ct,
            SaveDebugFrames ? Path.Combine(_workspace.Root, "scan-debug", DateTime.Now.ToString("yyyyMMdd-HHmmss")) : null);
        _workspace.SaveInstallation(choice.Id, inst);
        _settings.LastInstallationId = choice.Id;
        Show(inst);
        int uncertain = inst.Leds.Count(l => l.Status == LedStatus.Uncertain);
        // Posted, so it lands after the progress messages still on their way.
        _post(() => Status = $"Scan saved: {stop.Observations.ById.Count} of {inst.Leds.Count} LEDs identified, {uncertain} uncertain, the rest interpolated."
                             + (stop.Retake ? " The camera moved during the scan: keep it still and scan again." : ""));
    });

    private async Task Guarded(Func<Task> body)
    {
        try { await body(); }
        catch (OperationCanceledException) { _post(() => Status = "Cancelled. The lights are off."); }
        catch (Exception e) { _post(() => Status = e.Message); }
    }
}
