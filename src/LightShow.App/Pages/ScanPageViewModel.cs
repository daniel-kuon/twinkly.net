using System.Collections.ObjectModel;
using Avalonia.Data.Converters;
using CommunityToolkit.Mvvm.ComponentModel;
using LightShow.App.ViewModels;

namespace LightShow.App.Pages;

/// <summary>The steps of the Scan screen.</summary>
public enum ScanStep { Scan, Correct, Check }

/// <summary>The Scan screen: the scan wizard (<see cref="Scan"/>) and the correction with its checks
/// (<see cref="Correction"/>) as steps of one page, on one installation. The step that shows is the one that is
/// entered; changing between the wizard and the correction stops what the one that is left does (a capture, the
/// blinking LED, the slice) before the other is entered, so the two never drive the lights at once.</summary>
public sealed partial class ScanPageViewModel : PageViewModel, IInstallationPage
{
    private bool _isCurrent; // the Scan screen is the one showing
    private Task _leaving = Task.CompletedTask;

    public ScanPageViewModel(ScanViewModel scan, CorrectionViewModel correction) : base("Scan")
    {
        (Scan, Correction) = (scan, correction);
        scan.PropertyChanged += (_, e) => PartChanged(scan, e.PropertyName);
        correction.PropertyChanged += (_, e) => PartChanged(correction, e.PropertyName);
    }

    public ScanViewModel Scan { get; }
    public CorrectionViewModel Correction { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsScanStep))]
    public partial ScanStep Step { get; set; }
    public IReadOnlyList<ScanStep> Steps { get; } = Enum.GetValues<ScanStep>();
    public static FuncValueConverter<ScanStep, string> StepLabel { get; } = new(s => $"{(int)s + 1} {s}");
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
        Correction.IsCheckStep = newValue == ScanStep.Check;
        if (oldValue == ScanStep.Scan == IsScanStep) return; // Correct and Check are the same part
        // The top bar's picker takes the other part's list. Its selection is not announced yet: the shell would share
        // what the part had when it was last shown, before it has taken the shared installation (Enter).
        OnPropertyChanged(nameof(Installations));
        if (_isCurrent) _ = SwitchAsync(IsScanStep ? Correction : Scan); // else Entered() enters the step later
    }

    /// <summary>What the part that is left lit is off before the part that shows is entered (the order matters, as in
    /// <see cref="ShellViewModel"/>).</summary>
    private async Task SwitchAsync(PageViewModel left)
    {
        var all = _leaving = Task.WhenAll(_leaving, Leave(left)); // also a part that was left before and is not done yet
        IsSwitching = true;
        await all;
        if (_leaving != all) return; // changed again meanwhile: that change goes on from here
        IsSwitching = false;
        if (_isCurrent) Enter();
    }

    private static async Task Leave(PageViewModel part)
    {
        try { await part.LeaveAsync(); }
        catch (Exception) { /* as the shell: a part that fails to stop must not keep the other from showing */ }
    }

    /// <summary>The step's part takes the installation every screen shares; what it really has goes to the top bar.</summary>
    private void Enter()
    {
        Active.Entered();
        OnPropertyChanged(nameof(Selected));
    }

    public override void Entered()
    {
        _isCurrent = true;
        if (!IsSwitching) Enter(); // else the change of step that is under way does it
    }

    /// <summary>Leaving the screen stops both parts: the lights are off when the task is done.</summary>
    public override Task LeaveAsync()
    {
        _isCurrent = false;
        return Task.WhenAll(Scan.LeaveAsync(), Correction.LeaveAsync());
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
