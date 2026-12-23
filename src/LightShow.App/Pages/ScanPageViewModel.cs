using System.Collections.ObjectModel;
using Avalonia.Data.Converters;
using CommunityToolkit.Mvvm.ComponentModel;
using LightShow.App.ViewModels;

namespace LightShow.App.Pages;

/// <summary>The steps of the Scan screen.</summary>
public enum ScanStep { Scan, Correct, Check }

/// <summary>The Scan screen. It shows the guided scan (<see cref="Guided"/>): one process on the camera picture, for
/// which both parts are entered at once. With <see cref="IsAdvanced"/> it shows their own steps instead: the scan wizard (<see cref="Scan"/>) and the correction with its checks
/// (<see cref="Correction"/>) as steps of one page, on one installation. The step that shows is the one that is
/// entered; changing between the wizard and the correction stops what the one that is left does (a capture, the
/// blinking LED, the slice) before the other is entered, so the two never drive the lights at once.</summary>
public sealed partial class ScanPageViewModel : PageViewModel, IInstallationPage
{
    private bool _isCurrent; // the Scan screen is the one showing
    private bool _enter;     // the part that shows has not been entered since it was shown or since the screen was left
    private Task _leaving = Task.CompletedTask;

    public ScanPageViewModel(ScanViewModel scan, CorrectionViewModel correction) : base("Scan")
    {
        (Scan, Correction, Guided) = (scan, correction, new GuidedScanViewModel(scan, correction));
        scan.PropertyChanged += (_, e) => PartChanged(scan, e.PropertyName);
        correction.PropertyChanged += (_, e) => PartChanged(correction, e.PropertyName);
    }

    /// <summary>How long a step waits for the one before to stop; then it is entered anyway (as the shell's).</summary>
    public TimeSpan LeaveWait { get; init; } = TimeSpan.FromSeconds(5);

    public ScanViewModel Scan { get; }
    public CorrectionViewModel Correction { get; }
    public GuidedScanViewModel Guided { get; }

    /// <summary>The single steps with the 3D view, positions as numbers, the list of LEDs and the checks, instead of the guided scan.</summary>
    [ObservableProperty] public partial bool IsAdvanced { get; set; }

    partial void OnIsAdvancedChanged(bool value)
    {
        Step = ScanStep.Scan; // the guided scan has no steps; the advanced ones begin with the first
        OnPropertyChanged(nameof(Installations)); // both have the scan's now
        _enter = true;
        if (_isCurrent) _ = SwitchAsync(LeavePartsAsync());
    }

    private Task LeavePartsAsync() => Task.WhenAll(Guided.LeaveAsync(), Scan.LeaveAsync(), Correction.LeaveAsync());

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsScanStep))]
    public partial ScanStep Step { get; set; }
    public IReadOnlyList<ScanStep> Steps { get; } = Enum.GetValues<ScanStep>();
    /// <summary>"1 Scan", "2 Fix", "3 Check": the wizard calls the middle step Fix too, so not the enum name.</summary>
    public static FuncValueConverter<ScanStep, string> StepLabel { get; } = new(s => s switch { ScanStep.Scan => "1 Scan", ScanStep.Correct => "2 Fix", _ => "3 Check" });
    public bool IsScanStep => Step == ScanStep.Scan;

    /// <summary>The step that was left is still stopping what it did: the steps cannot be changed meanwhile.</summary>
    [ObservableProperty] public partial bool IsSwitching { get; private set; }

    private PageViewModel Active => IsScanStep ? Scan : Correction;

    private void PartChanged(PageViewModel part, string? name)
    {
        if (name == nameof(Selected) && part == Active) OnPropertyChanged(name); // the shell shares it on this
    }

    partial void OnStepChanged(ScanStep oldValue, ScanStep newValue)
    {
        Correction.IsCheckStep = newValue == ScanStep.Check; // ends the slice and a check capture when Check is left
        bool otherPart = oldValue == ScanStep.Scan != IsScanStep; // Correct and Check are the same part
        // The top bar's picker takes the other part's list. Its selection is not announced yet: the shell would share
        // what the part had when it was last shown, before it has taken the shared installation (Enter).
        if (otherPart) OnPropertyChanged(nameof(Installations));
        if (oldValue == ScanStep.Scan && Scan.Cameras.Count > 0) // fixing and checking go on with the camera of the scan
        {
            Correction.Verification.Cameras.Clear();
            foreach (string name in Scan.Cameras) Correction.Verification.Cameras.Add(name);
            Correction.Verification.CameraIndex = Scan.CameraIndex;
        }
        if (!_isCurrent || !IsAdvanced)
        {
            _enter |= otherPart; // nothing runs, or both parts are left: they are entered later
            return;
        }
        _enter |= otherPart;
        _ = SwitchAsync(otherPart ? (IsScanStep ? (PageViewModel)Correction : Scan).LeaveAsync()
            : newValue == ScanStep.Check ? Correction.StopPlacingCommand.ExecuteAsync(null) // placing by camera and a gap pass have their buttons on Correct
            : Correction.Verification.CaptureCommand.ExecutionTask ?? Task.CompletedTask);  // cancelled above
    }

    /// <summary>What the step that is left does has ended (its lights are off) before the step that shows can be used,
    /// and before its part is entered (the order matters, as in <see cref="ShellViewModel"/>). A step that hangs
    /// while stopping does not lock the screen: after <see cref="LeaveWait"/> the next one is entered anyway; what
    /// the other still holds, it holds through the hardware lease.</summary>
    private async Task SwitchAsync(Task leave)
    {
        var all = _leaving = Task.WhenAll(_leaving, Quiet(leave)); // also a step that was left before and is not done yet
        IsSwitching = true;
        try { await all.WaitAsync(LeaveWait); }
        catch (TimeoutException) { /* entered anyway */ }
        if (_leaving != all) return; // changed again meanwhile: that change goes on from here
        _leaving = Task.CompletedTask;
        IsSwitching = false;
        if (_isCurrent && _enter) Enter();
    }

    private static async Task Quiet(Task leave)
    {
        try { await leave; }
        catch (Exception) { /* as the shell: a part that fails to stop must not keep the other from showing */ }
    }

    /// <summary>The step's part takes the installation every screen shares; what it really has goes to the top bar.</summary>
    private void Enter()
    {
        _enter = false;
        if (IsAdvanced) Active.Entered();
        else
        {
            Scan.Entered();
            Correction.Entered();
            Guided.Entered();
        }
        OnPropertyChanged(nameof(Selected));
    }

    public override void Entered()
    {
        _isCurrent = true;
        if (IsSwitching) _enter = true; // the change of step that is under way does it
        else Enter();
    }

    /// <summary>The corrections, whatever step shows (the scan's stops are drafted as they are captured).</summary>
    public override void SaveNow() => Correction.SaveNow();

    /// <summary>Leaving the screen stops both parts: the lights are off when the task is done.</summary>
    public override Task LeaveAsync()
    {
        _isCurrent = false;
        return LeavePartsAsync();
    }

    // ----- installation (the top bar): the part's that shows -----

    public ObservableCollection<InstallationChoice> Installations => IsScanStep ? Scan.Installations : Correction.Installations;

    public InstallationChoice? Selected
    {
        get => IsScanStep ? Scan.Selected : Correction.Selected;
        set
        {
            if (value == null) return; // the picker lets go of its selection while the list is read again: that is no choice
            if (IsScanStep) Scan.Selected = value;
            else Correction.Selected = value;
        }
    }
}
