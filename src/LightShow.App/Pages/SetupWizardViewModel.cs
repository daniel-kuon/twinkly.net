using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Data.Converters;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.App.Controls;
using LightShow.App.ViewModels;
using LightShow.Core;

namespace LightShow.App.Pages;

/// <summary>The steps of the "New lights" page.</summary>
public enum SetupStep { Lights, Installation, Speed, Scan, Fix, Check, Done }

/// <summary>A device of the device list with a tick: "set this one up".</summary>
public sealed partial class SetupDevice(DeviceItemViewModel item, bool use) : ObservableObject
{
    public DeviceItemViewModel Item => item;
    [ObservableProperty] public partial bool Use { get; set; } = use;
}

/// <summary>The "New lights" page: walks new lights from the network to a checked scan, step by step. It owns no
/// device, scan or correction logic: it drives the Devices screen's and the Scan screen's own view models (only one
/// page is entered at a time) and writes the installation the way the Installations screen does. Nothing lights
/// before a button that says so is pressed; the step that is left stops what it lit before the next can be used.</summary>
public sealed partial class SetupWizardViewModel : PageViewModel
{
    private const string SlowToStop = "The last step is slow to stop. If lights are still on, wait a moment.";

    /// <summary>"Not now": the installation files (full path without extension) that step 1 does not offer to
    /// continue any more while the app runs. Not saved; shared by every wizard of this run.</summary>
    private static readonly HashSet<string> NotNowPaths = new(StringComparer.OrdinalIgnoreCase);

    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly Action<string>? _navigate;
    private readonly Dictionary<string, bool> _ticks = []; // by device id: the ticks the user set, and all of them once Next left Lights
    private HashSet<string>? _members;                     // the devices that hang in an installation; read when first asked after entering
    private Task _leaving = Task.CompletedTask;
    private bool _isCurrent;   // the page is the one showing
    private bool _switching;   // the step that was left is still stopping
    private bool _busy;        // Next is checking or writing
    private bool _searched;    // this run has searched the network
    private bool _scanEntered; // the Scan screen's view model is entered (for one of the steps Scan, Fix, Check)
    private bool _enter;       // the page was shown while Next was at work: the step is entered when Next is done
    private bool _nameEdited, _settingName;
    private (ScanMode Mode, double Tree, double Wall)? _ownShape; // the shape picked for a new installation, while an existing one's shows
    private string? _createdId, _createdName;      // the installation this run created
    private (ScanMode Mode, double? Size, bool Own)? _shape; // the shape of step 2, until the Scan step has taken it; Own: picked for a new installation

    /// <param name="hasCamera">A camera service is registered (cameras are not listed up front: that can hang).</param>
    /// <param name="navigate">Shows the screen with this title.</param>
    public SetupWizardViewModel(Workspace workspace, AppSettings settings, DevicesViewModel devices, ScanPageViewModel scanPage,
        bool hasCamera, Action<string>? navigate = null) : base("New lights", "Setup")
    {
        (_workspace, _settings, _navigate, Devices, ScanPage, HasCamera) = (workspace, settings, navigate, devices, scanPage, hasCamera);
        try { IsFirstStart = devices.Items.Count == 0 && devices.Notice == null && workspace.InstallationIds().Count == 0; }
        catch (Exception e) when (InstallationsViewModel.IsFileError(e)) { /* not readable is not "nothing there" */ }

        devices.Items.CollectionChanged += ItemsChanged;
        devices.DiscoverCommand.PropertyChanged += (_, _) => Refresh();
        scanPage.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ScanPageViewModel.IsSwitching)) Refresh(); };
        scanPage.Scan.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ScanViewModel.IsBusy)) Refresh(); };
        scanPage.Scan.Loaded += PushShape; // also after the question about another installation's unsaved stops was answered
        scanPage.Correction.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(CorrectionViewModel.NeedsALook) or nameof(CorrectionViewModel.IsFlat)) OnPropertyChanged(nameof(Hint));
        };
    }

    /// <summary>How long a step waits for the one before to stop; then it is entered anyway (as the shell's).</summary>
    public TimeSpan LeaveWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>No device and no installation when the app started: it opens on this page.</summary>
    public bool IsFirstStart { get; }
    public DevicesViewModel Devices { get; }
    public ScanPageViewModel ScanPage { get; }
    public bool HasCamera { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLights), nameof(IsInstallation), nameof(IsSpeed), nameof(IsScan), nameof(IsFix), nameof(IsFixOrCheck), nameof(IsDone), nameof(Hint))]
    public partial SetupStep Step { get; private set; }
    public IReadOnlyList<SetupStep> Steps { get; } = Enum.GetValues<SetupStep>();
    public static FuncValueConverter<SetupStep, string> StepLabel { get; } = new(s => $"{(int)s + 1} {s}");

    public bool IsLights => Step == SetupStep.Lights;
    public bool IsInstallation => Step == SetupStep.Installation;
    public bool IsSpeed => Step == SetupStep.Speed;
    public bool IsScan => Step == SetupStep.Scan;
    public bool IsFix => Step == SetupStep.Fix;
    public bool IsFixOrCheck => Step is SetupStep.Fix or SetupStep.Check;
    public bool IsDone => Step == SetupStep.Done;

    /// <summary>The step that was left is still stopping what it did, or Next is at work: nothing can be done meanwhile.</summary>
    public bool IsSwitching => _switching || _busy || ScanPage.IsSwitching;
    /// <summary>Back and Next can be pressed: nothing is switching, capturing or searching.</summary>
    public bool CanGo => !IsSwitching && !ScanPage.Scan.IsBusy && !Devices.DiscoverCommand.IsRunning;
    /// <summary>The step that shows can be used: nothing is switching and no question is open.</summary>
    public bool CanUse => !IsSwitching && ConfirmText == null;

    /// <summary>One line: what to do on this step.</summary>
    public string Hint => Step switch
    {
        SetupStep.Lights => "Tick the lights to set up. Test colors shows which string is which.",
        SetupStep.Installation => "Where do these lights hang? Name it and pick its shape.",
        SetupStep.Speed => "Optional: test how fast each controller shows frames. Next skips it.",
        SetupStep.Scan => HasCamera ? "Capture the lights with the camera, then save." : "No camera here: press Scan later and scan on a phone.",
        SetupStep.Fix => ScanPage.Correction.NeedsALook is var n && n == 0 ? "Nothing to fix: every LED was found."
            : $"{n} LEDs need a look. Fix automatically, then check the rest in the list.",
        SetupStep.Check => ScanPage.Correction.IsFlat ? "Switch the slice on and move it: the lit band should stay clean."
            : "Stand where you did not scan from, then Capture and check.",
        _ => "Ready. Pick what to do next.",
    };

    /// <summary>What keeps Next from going on, or what the user should know about the choice (one line, at most 120 characters).</summary>
    [ObservableProperty] public partial string? Warning { get; private set; }

    // ----- step 1: lights -----

    /// <summary>Every device of the device list, in its order.</summary>
    public ObservableCollection<SetupDevice> Lights { get; } = [];
    /// <summary>The ticked devices, in the order of the device list (the chain order of a new installation).</summary>
    public IEnumerable<DeviceItemViewModel> Ticked => Lights.Where(l => l.Use).Select(l => l.Item);

    /// <summary>Installations with devices that are not scanned, need a rescan, or have a stops draft, without those
    /// "Not now" was pressed for; filled on entering Lights.</summary>
    public ObservableCollection<InstallationChoice> Unfinished { get; } = [];
    [ObservableProperty] public partial InstallationChoice? UnfinishedChoice { get; set; }

    // ----- step 2: installation -----

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanPickShape))] public partial bool IsNew { get; set; } = true;
    /// <summary>The shape is the wizard's to pick for a new installation only; an existing one's is shown and kept.</summary>
    public bool CanPickShape => IsNew;
    [ObservableProperty] public partial string Name { get; set; } = "";
    public ObservableCollection<InstallationChoice> Existing { get; } = [];
    [ObservableProperty] public partial InstallationChoice? ExistingChoice { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModeIndex), nameof(IsTree), nameof(Size), nameof(SizeLabel))]
    public partial ScanMode Mode { get; set; } = ScanMode.Tree3D;
    /// <summary>For the choice box: 0 tree, 1 wall (as <see cref="ScanViewModel.ModeIndex"/>).</summary>
    public int ModeIndex { get => (int)Mode; set => Mode = (ScanMode)Math.Clamp(value, 0, 1); }
    public bool IsTree => Mode == ScanMode.Tree3D;
    /// <summary>Height of the lit part of the tree in meters, 0.1 to 50.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Size))] public partial double TreeHeight { get; set; } = 2.0;
    /// <summary>Width of the lit area of the wall in meters, 0.1 to 50.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Size))] public partial double WallWidth { get; set; } = 1.0;
    /// <summary>The size of the shape that is picked, for the one box that shows it.</summary>
    public double Size
    {
        get => IsTree ? TreeHeight : WallWidth;
        set { if (IsTree) TreeHeight = value; else WallWidth = value; }
    }
    public string SizeLabel => IsTree ? "Tree height" : "Wall width";

    partial void OnTreeHeightChanged(double value)
    {
        if (NumberText.Clamp(value, 0.1, 50) is var inRange && inRange != value) TreeHeight = inRange; // comes back here
    }

    partial void OnWallWidthChanged(double value)
    {
        if (NumberText.Clamp(value, 0.1, 50) is var inRange && inRange != value) WallWidth = inRange;
    }

    /// <summary>The installation the wizard works on, once Next of step 2 wrote it.</summary>
    public string? InstallationId { get; private set; }

    // ----- step 5: fix -----

    /// <summary>What the last "Fix automatically" did: what its camera pass said (how many LEDs it placed, or why it
    /// could not run), then how many strays were put between their neighbours; null before it and after the step was left.</summary>
    [ObservableProperty] public partial string? FixStatus { get; private set; }

    // ----- done, cancel -----

    /// <summary>What was set up, a line each.</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    /// <summary>The question Cancel asks about the installation this run created, or null.</summary>
    [ObservableProperty] public partial string? ConfirmText { get; private set; }

    /// <summary>One line of at most <paramref name="max"/> characters, ending in "…" when it was cut: for names and
    /// messages that come from the network or the system.</summary>
    internal static string Clip(string text, int max) => NetText.OneLine(text, max, "…");

    private bool Warn(string text)
    {
        Warning = Clip(text, 120);
        return false;
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(IsSwitching)); // the shell listens for this one
        OnPropertyChanged(nameof(CanGo));
        OnPropertyChanged(nameof(CanUse));
        NextCommand.NotifyCanExecuteChanged();
        BackCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        ScanLaterCommand.NotifyCanExecuteChanged();
        FixAllCommand.NotifyCanExecuteChanged();
        ContinueCommand.NotifyCanExecuteChanged();
        NotNowCommand.NotifyCanExecuteChanged();
    }

    partial void OnStepChanged(SetupStep value) => Refresh();
    partial void OnConfirmTextChanged(string? value) => Refresh();
    partial void OnIsNewChanged(bool value) => ChoiceChanged();
    partial void OnExistingChoiceChanged(InstallationChoice? value) => ChoiceChanged();
    partial void OnUnfinishedChoiceChanged(InstallationChoice? value)
    {
        ContinueCommand.NotifyCanExecuteChanged();
        NotNowCommand.NotifyCanExecuteChanged();
    }

    partial void OnNameChanged(string value)
    {
        if (!_settingName) _nameEdited = true; // from here on the name is the user's
    }

    private void SetName(string name)
    {
        _settingName = true;
        Name = name;
        _settingName = false;
    }

    // ----- the device rows -----

    private void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
            for (int i = 0; i < e.NewItems.Count; i++)
                Lights.Insert(Math.Min(e.NewStartingIndex + i, Lights.Count), Row((DeviceItemViewModel)e.NewItems[i]!));
        else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null)
            foreach (var row in Lights.Where(l => e.OldItems.Contains(l.Item)).ToList()) Lights.Remove(row);
        else
        {
            Lights.Clear();
            foreach (var item in Devices.Items) Lights.Add(Row(item));
        }
        OnPropertyChanged(nameof(Ticked));
    }

    /// <summary>A row with the tick it had; a device without one is ticked if it hangs in no installation.</summary>
    private SetupDevice Row(DeviceItemViewModel item)
    {
        string id = item.Info.Id;
        var row = new SetupDevice(item, _ticks.TryGetValue(id, out bool use) ? use : !Members().Contains(id));
        row.PropertyChanged += (_, _) =>
        {
            _ticks[id] = row.Use;
            OnPropertyChanged(nameof(Ticked));
        };
        return row;
    }

    private HashSet<string> Members()
    {
        if (_members != null) return _members;
        _members = [];
        try
        {
            foreach (string id in _workspace.InstallationIds())
                if (Read(id) is { } inst) _members.UnionWith(inst.Devices.Select(d => d.Id));
        }
        catch (Exception e) when (InstallationsViewModel.IsFileError(e)) { /* the folder cannot be read: every device counts as new */ }
        return _members;
    }

    /// <summary>The installation as it is saved, or null if it is not there or cannot be read.</summary>
    private Installation? Read(string id)
    {
        try { return _workspace.LoadInstallation(id); }
        catch (Exception e) when (InstallationsViewModel.IsFileError(e)) { return null; }
    }

    /// <summary>The installation becomes the one every screen works on.</summary>
    private void Share(string? id)
    {
        try { _settings.LastInstallationId = id; } // saved on change
        catch (Exception) { /* not saved: it still holds until the app closes (as the shell) */ }
    }

    // ----- switching -----
    // ponytail: the shape of ScanPageViewModel.SwitchAsync, copied (that code was just reviewed and is not touched).
    // A third copy is the moment to share one helper with the shell and the Scan screen.

    private static bool IsScanPart(SetupStep step) => step is SetupStep.Scan or SetupStep.Fix or SetupStep.Check;

    /// <summary>Stops what the step does; when the task is done its lights are off.</summary>
    /// <param name="to">The step that follows, or null when the wizard itself is left.</param>
    private async Task Leave(SetupStep from, SetupStep? to)
    {
        if (from == SetupStep.Fix)
        {
            // "Fix automatically" ends first (its camera pass switches the lights off as it ends); then what was
            // corrected is saved, wherever the wizard goes from here.
            FixAllCancelCommand.Execute(null);
            try { await (FixAllCommand.ExecutionTask ?? Task.CompletedTask); }
            catch (OperationCanceledException) { /* ended, as asked */ }
            catch (Exception e) { Warn("Fix automatically failed: " + e.Message); } // the step is left all the same: its lights go off below
            ScanPage.Correction.SaveCommand.Execute(null);
            FixStatus = null;
        }
        if (IsScanPart(from))
        {
            if (to is { } next && IsScanPart(next)) return; // the Scan screen's own step change stops what its part did
            _scanEntered = false;
            await ScanPage.LeaveAsync();
            return;
        }

        // Ends a search, a color test and the frame-rate test; on the other steps there is nothing to end.
        Devices.DiscoverCancelCommand.Execute(null);
        await Task.WhenAll(Devices.LeaveAsync(), Devices.DiscoverCommand.ExecutionTask ?? Task.CompletedTask);
    }

    private static async Task Quiet(Task leave)
    {
        try { await leave; }
        catch (Exception) { /* as the shell: a step that fails to stop must not keep the next from showing */ }
    }

    /// <summary>What the current step does has ended (its lights are off) when this returns, or <see cref="LeaveWait"/>
    /// is over: a step that hangs while stopping does not lock the wizard; what it still holds, it holds through the
    /// hardware lease. False if the step was left again meanwhile: that change goes on from here.</summary>
    private async Task<bool> LeaveStepAsync(SetupStep? to)
    {
        var all = _leaving = Task.WhenAll(_leaving, Quiet(Leave(Step, to))); // also a step that was left before and is not done yet
        _switching = true;
        Refresh();
        try { await all.WaitAsync(LeaveWait); }
        catch (TimeoutException) { Warning = SlowToStop; }
        if (_leaving != all) return false;
        _leaving = Task.CompletedTask;
        _switching = false;
        Refresh();
        return true;
    }

    private async Task GoAsync(SetupStep to)
    {
        if (await LeaveStepAsync(to)) Show(to);
    }

    /// <summary>The step shows; it is entered now if the page is showing, else when it is shown again.</summary>
    private void Show(SetupStep step)
    {
        Step = step;
        if (_isCurrent) Enter();
    }

    /// <summary>The step that shows reads what it works on. Lights nothing.</summary>
    private void Enter()
    {
        _enter = false;
        _members = null;
        Devices.Entered(); // the device list as it is now (the Devices screen may have changed it); the rows keep their ticks
        switch (Step)
        {
            case SetupStep.Lights:
                LoadUnfinished();
                if (_searched) break;
                _searched = true;
                _ = Devices.DiscoverCommand.ExecuteAsync(null); // lights nothing; what goes wrong is in Devices.Notice
                break;
            case SetupStep.Installation:
                try { InstallationChoice.Reload(Existing, _workspace); }
                catch (Exception e) when (InstallationsViewModel.IsFileError(e)) { Existing.Clear(); }
                if (ExistingChoice is { } choice && !Existing.Contains(choice)) ExistingChoice = null;
                if (!_nameEdited && Ticked.FirstOrDefault() is { } first) SetName(NetText.OneLine(first.Name, 40)); // a name to keep: no "…"
                ShowShape();
                if (ScannedWarning() is { } warning) Warning = warning; // else what is there stays (a step that was slow to stop)
                break;
            case SetupStep.Scan or SetupStep.Fix or SetupStep.Check:
                // The Scan screen's own step change stops what the step before did (IsSwitching says when it is done).
                ScanPage.Step = Step switch { SetupStep.Scan => ScanStep.Scan, SetupStep.Fix => ScanStep.Correct, _ => ScanStep.Check };
                if (InstallationId is { } gone && Read(gone) == null)
                {
                    // Deleted (on the Installations screen, while the wizard was left): nothing to scan and nothing
                    // to make the one every screen works on. Step 2 says where the lights hang, again.
                    string name = Clip((_createdId == gone ? _createdName : ExistingChoice?.Name) ?? "", 40);
                    if (_createdId == gone) (_createdId, _createdName) = (null, null);
                    (InstallationId, _shape, Step) = (null, null, SetupStep.Installation);
                    Enter();
                    Warn($"'{name}' is gone. Pick where these lights hang.");
                    return;
                }
                if (!_scanEntered)
                {
                    _scanEntered = true;
                    if (InstallationId != null) Share(InstallationId); // another screen may have picked another one meanwhile
                    ScanPage.Entered();
                }
                PushShape();
                break;
            case SetupStep.Done:
                Summary = Summarize();
                break;
        }
        OnPropertyChanged(nameof(Hint));
    }

    /// <summary>The shape of step 2 reaches the Scan step once, when that is on the wizard's installation; after that
    /// the Scan step's own values hold. The shape picked for a new installation is set whatever the Scan step holds
    /// (with unsaved stops of another shape the Scan step asks before it throws them away). An existing installation's
    /// shape is set only if nothing is unsaved: stops that were captured and not saved keep the shape they were captured with.</summary>
    private void PushShape()
    {
        var scan = ScanPage.Scan;
        if (!_scanEntered || _shape is not { } shape || InstallationId == null || scan.Selected?.Id != InstallationId) return;
        _shape = null;
        if (!shape.Own && scan.Unsaved) return;
        scan.Mode = shape.Mode;
        if (shape.Size is not { } size) return; // a wall that was never captured: its width is the Scan step's to set
        if (shape.Mode == ScanMode.Tree3D) scan.TreeHeight = size;
        else scan.WallWidth = size;
    }

    public override void Entered()
    {
        _isCurrent = true;
        // Not while a change of step is under way (it enters the step it ends on) or Next is at work (it enters the
        // step when it is done), nor while Cancel's question is open (Cancel has stopped the step; "Back" enters it).
        if (_switching || _busy) _enter = true;
        else if (ConfirmText == null) Enter();
    }

    /// <summary>Leaving the page stops the step that shows: the lights are off when the task is done. The wizard keeps
    /// its place; coming back continues there.</summary>
    public override Task LeaveAsync()
    {
        _isCurrent = false;
        return Task.WhenAll(_leaving, Quiet(Leave(Step, null)));
    }

    // ----- Back, Next -----

    private bool CanNext => CanGo && ConfirmText == null && !IsDone;
    private bool CanBack => CanGo && ConfirmText == null && Step is not (SetupStep.Lights or SetupStep.Done);
    // Not while a capture runs: that has its own Stop, and the two are not to be mixed up.
    private bool CanCancel => !IsSwitching && !ScanPage.Scan.IsBusy && ConfirmText == null && !IsDone;
    private bool CanScanLater => !IsSwitching && ConfirmText == null;

    [RelayCommand(CanExecute = nameof(CanNext))]
    private async Task NextAsync()
    {
        if (IsDone) return;
        Warning = null;
        _busy = true;
        Refresh();
        try
        {
            if (IsLights)
            {
                if (await CheckLightsAsync()) Show(SetupStep.Installation); // the step is left already
                return;
            }
            if (IsInstallation && !SaveInstallation()) return;
            if (IsScan && !await ScanSavedAsync()) return;
            await GoAsync(Step + 1);
        }
        finally
        {
            _busy = false;
            Refresh();
            if (_enter && _isCurrent && !_switching && ConfirmText == null) Enter(); // shown again meanwhile, and Next stayed on the step
        }
    }

    [RelayCommand(CanExecute = nameof(CanBack))]
    private async Task BackAsync()
    {
        if (Step is SetupStep.Lights or SetupStep.Done) return;
        Warning = null;
        await GoAsync(Step - 1);
    }

    /// <summary>Every ticked device answers and has LEDs. A color test is ended first: device calls must not overlap.</summary>
    private async Task<bool> CheckLightsAsync()
    {
        var ticked = Ticked.ToList();
        if (ticked.Count == 0) return Warn("Tick at least one device.");
        if (!await LeaveStepAsync(SetupStep.Installation)) return false;
        if (Devices.Busy() is { } busy) return Warn(busy); // e.g. a bake that goes on: its devices are not connected again under it
        foreach (var item in ticked)
        {
            await item.ConnectCommand.ExecuteAsync(null); // never throws: what went wrong is the item's status
            string name = Clip(item.Name, 40);
            if (!item.IsConnected) return Warn($"'{name}' did not answer. Is it on and on this Wi-Fi?");
            if (item.Info.PixelCount <= 0) return Warn($"'{name}' reports 0 LEDs. Set its LED count in the Twinkly app, then search again.");
        }
        foreach (var row in Lights) _ticks[row.Item.Info.Id] = row.Use; // from here on they are this run's, whatever installation they end up in
        return true;
    }

    /// <summary>The Scan step's result is saved (Next saves one that is solved and not saved yet) and the installation
    /// is scanned with the devices it has now. A question the save raises (a demo result over a real scan) stays on
    /// the step, and so do unsaved stops of another installation: nothing of that one is saved from here.</summary>
    private async Task<bool> ScanSavedAsync()
    {
        var scan = ScanPage.Scan;
        if (InstallationId is { } id && scan.Selected?.Id == id)
        {
            if (scan.Unsaved && scan.SaveCommand.CanExecute(null)) await scan.SaveCommand.ExecuteAsync(null); // never throws: what went wrong is its status
            if (!scan.Unsaved && Read(id) is { } inst && InstallationsViewModel.StateOf(inst) == ScanState.Scanned) return true;
        }
        else if (InstallationId is { } mine && scan.ConfirmText == null && !scan.IsBusy && scan.Installations.FirstOrDefault(c => c.Id == mine) is { } choice)
            // The Scan step is on another installation (its unsaved stops were kept with "No"): picking the wizard's
            // asks about them again, or changes over if they are gone meanwhile. The user is not left scanning the other one.
            scan.Selected = choice;
        return Warn(scan.ConfirmText != null ? "Answer the question first." : "Capture and save a scan first, or press Scan later.");
    }

    // ----- Continue -----

    /// <summary>What was set up earlier and still waits for its scan: installations with devices that are not
    /// scanned, whose devices changed since, or that have stops captured and not saved. One that cannot be read is left out.</summary>
    private void LoadUnfinished()
    {
        var now = new List<InstallationChoice>();
        try
        {
            foreach (string id in _workspace.InstallationIds())
                if (!NotNowPaths.Contains(PathOf(id)) && Read(id) is { Devices.Count: > 0 } inst
                    && (InstallationsViewModel.StateOf(inst) != ScanState.Scanned || _workspace.LoadStops(id, draft: true) != null))
                    now.Add(new InstallationChoice(id, inst.Name));
        }
        catch (Exception e) when (InstallationsViewModel.IsFileError(e)) { /* the folder cannot be read: nothing to continue */ }
        if (!now.SequenceEqual(Unfinished)) // a list that is the same is not touched: the box keeps its choice
        {
            var choice = UnfinishedChoice;
            Unfinished.Clear();
            foreach (var c in now) Unfinished.Add(c);
            UnfinishedChoice = choice; // the box let go of it when the list was cleared
        }
        if (UnfinishedChoice is { } old && !Unfinished.Contains(old)) UnfinishedChoice = null; // nothing is picked for the user
    }

    private string PathOf(string id) => Path.Combine(_workspace.InstallationsFolder, id);

    private bool CanContinue => IsLights && CanUse && UnfinishedChoice != null;

    /// <summary>The picked installation is left as it is and not offered again while the app runs (one that is
    /// meant to stay unscanned). Nothing is deleted or written.</summary>
    [RelayCommand(CanExecute = nameof(CanContinue))]
    private void NotNow()
    {
        if (UnfinishedChoice is not { } choice) return;
        NotNowPaths.Add(PathOf(choice.Id));
        LoadUnfinished();
    }

    /// <summary>Goes on with an installation that was set up earlier: its devices are the ticked ones, step 2 is
    /// "add to" it, every screen works on it, and the Scan step shows with its own values (no shape is pushed; nothing
    /// is written). It is not this run's: Cancel keeps it without asking.</summary>
    [RelayCommand(CanExecute = nameof(CanContinue))]
    private async Task Continue()
    {
        if (!IsLights || UnfinishedChoice is not { } choice) return;
        Warning = null;
        if (Read(choice.Id) is not { } inst)
        {
            LoadUnfinished(); // gone meanwhile
            return;
        }
        foreach (var row in Lights) row.Use = inst.Devices.Any(d => d.Id == row.Item.Info.Id);
        foreach (var row in Lights) _ticks[row.Item.Info.Id] = row.Use; // this run's from here on, as after Next
        IsNew = false;
        try { InstallationChoice.Reload(Existing, _workspace); }
        catch (Exception e) when (InstallationsViewModel.IsFileError(e)) { Existing.Clear(); }
        ExistingChoice = Existing.FirstOrDefault(c => c.Id == choice.Id);
        (InstallationId, _shape) = (choice.Id, null);
        Share(choice.Id);
        await GoAsync(SetupStep.Scan);
    }

    // ----- Fix automatically -----

    private bool CanFix => IsFix && CanUse;

    /// <summary>One press: looks for the LEDs the scan did not see with the camera (only with a camera and such LEDs;
    /// this lights them one at a time), puts stray LEDs between their neighbours, and saves. Cancel ends the camera
    /// pass (lights off) and leaves the rest undone.</summary>
    [RelayCommand(IncludeCancelCommand = true, CanExecute = nameof(CanFix))]
    private async Task FixAll(CancellationToken ct)
    {
        var correction = ScanPage.Correction;
        if (InstallationId is not { } id || correction.Selected?.Id != id) return;
        FixStatus = null;
        correction.SaveCommand.Execute(null); // corrections that are pending: the file is what gets fixed
        if (HasCamera && Read(id) is { } inst && GapFillService.Gaps(inst.Leds).Count > 0)
        {
            using var cancel = ct.Register(() => correction.FillGapsCancelCommand.Execute(null));
            await correction.FillGapsCommand.ExecuteAsync(null); // never throws; the lights are off when it ends
            FixStatus = Clip(correction.Status, 120);
        }
        if (ct.IsCancellationRequested || correction.Selected?.Id != id) return;
        correction.PlaceStraysCommand.Execute(null);
        FixStatus = Clip(FixStatus is { } pass ? $"{pass} {correction.Status}" : correction.Status, 120); // "Saved." comes next
        correction.SaveCommand.Execute(null);
    }

    /// <summary>Writes the installation: a new one (the same file every time Next is pressed) or the ticked devices at
    /// the end of an existing one, through <see cref="InstallationItemViewModel"/> so that it changes exactly as on the
    /// Installations screen (kept positions, new LEDs unscanned, needs a rescan).</summary>
    private bool SaveInstallation()
    {
        if (!IsNew && ExistingChoice == null) return Warn("Pick an installation.");
        try
        {
            string id;
            Installation inst;
            string name = Name.Trim() is { Length: > 0 } typed ? typed : "New installation";
            if (IsNew)
            {
                id = _createdId ?? Guid.NewGuid().ToString("N");
                if ((_createdId != null ? Read(id) : null) is { } made) inst = made;
                else _workspace.SaveInstallation(id, inst = new Installation { Name = name }); // empty first, then ticked like any other
                (_createdId, _createdName) = (id, name);
            }
            else
            {
                id = ExistingChoice!.Id;
                if (_createdId is { } created && created != id)
                {
                    // The one this run made is not wanted after all. A scan that was saved into it meanwhile is not thrown away.
                    if (Read(created) is { } old && InstallationsViewModel.StateOf(old) == ScanState.Unscanned) _workspace.DeleteInstallation(created);
                    (_createdId, _createdName) = (null, null);
                }
                inst = _workspace.LoadInstallation(id);
            }

            var ids = Ticked.Select(t => t.Info.Id).ToHashSet();
            var item = new InstallationItemViewModel(_workspace, id, inst, _workspace.LoadRegistry());
            // ponytail: every tick saves the file, as on the Installations screen (a handful of devices); if that ever
            // shows, give InstallationItemViewModel a way to set all ticks at once.
            foreach (var choice in item.Devices) choice.IsOn = ids.Contains(choice.Device.Id) || (!IsNew && choice.IsOn);
            if (IsNew) inst.Name = name;
            // The shape is the wizard's only for the installation it made; one that is scanned (Back after the Scan
            // step) keeps its mode until a new scan is saved.
            if (IsNew && InstallationsViewModel.StateOf(inst) == ScanState.Unscanned)
            {
                inst.Mode = Mode;
                if (IsTree) inst.Height = (float)TreeHeight;
            }
            _workspace.SaveInstallation(id, inst); // everything, also what a tick could not save

            InstallationId = id;
            Share(id);
            _shape = (Mode, IsNew || IsTree ? Size : WallWidthOf(id), IsNew); // an existing one's: what its file and its stops say
            return true;
        }
        catch (Exception e) when (InstallationsViewModel.IsFileError(e)) { return Warn("Not saved: " + Reason(e)); }
    }

    /// <summary>The "is scanned" warning while an existing, scanned installation is chosen that a ticked device is not
    /// yet a member of; else null.</summary>
    private string? ScannedWarning() =>
        !IsNew && ExistingChoice is { } choice && Read(choice.Id) is { } inst
        && InstallationsViewModel.StateOf(inst) == ScanState.Scanned && Ticked.Any(t => inst.Devices.All(d => d.Id != t.Info.Id))
            ? Clip($"'{Clip(inst.Name, 40)}' is scanned: adding lights means scanning all of it again.", 120)
            : null;

    /// <summary>Another choice on step 2: what was said about the one before no longer holds.</summary>
    private void ChoiceChanged()
    {
        if (!IsInstallation) return;
        Warning = ScannedWarning();
        ShowShape();
    }

    /// <summary>An existing installation's shape is shown, not picked: its mode, and the height (tree) or the width its
    /// stops were last solved with (wall). Going back to "new" brings back what was picked for a new one.</summary>
    private void ShowShape()
    {
        if (IsNew)
        {
            if (_ownShape is { } own) (Mode, TreeHeight, WallWidth) = own;
            _ownShape = null;
            return;
        }
        _ownShape ??= (Mode, TreeHeight, WallWidth);
        if (ExistingChoice is not { } choice || Read(choice.Id) is not { } inst) return;
        Mode = inst.Mode;
        if (IsTree) TreeHeight = inst.Height;
        else if (WallWidthOf(choice.Id) is { } width) WallWidth = width;
    }

    /// <summary>The width the wall's stops were last captured or solved for; null if it has none.</summary>
    private double? WallWidthOf(string id) => (_workspace.LoadStops(id, draft: true) ?? _workspace.LoadStops(id)) is { Size: > 0 } stops ? stops.Size : null;

    /// <summary>Why a file operation failed, without the way to the file: the system's messages name the full path,
    /// and a warning of 120 characters must keep the reason.</summary>
    private static string Reason(Exception e) => System.Text.RegularExpressions.Regex.Replace(e.Message, @"'([^']*[\\/][^']*)'",
        m => $"'{Path.GetFileName(m.Groups[1].Value.TrimEnd('\\', '/'))}'");

    // ----- Scan later, Done -----

    /// <summary>Ends the wizard without a scan (there may be no camera here).</summary>
    [RelayCommand(CanExecute = nameof(CanScanLater))]
    private Task ScanLaterAsync() => GoAsync(SetupStep.Done);

    private string Summarize()
    {
        if (InstallationId is not { } id || Read(id) is not { } inst) return "";
        int Count(LedStatus status) => inst.Leds.Count(l => l.Status == status);
        bool scanned = InstallationsViewModel.StateOf(inst) == ScanState.Scanned;
        int tested = inst.Devices.Count(d => Devices.Items.Any(i => i.Info.Id == d.Id && i.Info.Timing != null));
        return string.Join('\n',
            $"'{Clip(inst.Name, 40)}': {inst.Devices.Count} devices, {inst.Leds.Count} LEDs.",
            !scanned ? "Not scanned yet."
                : $"{Count(LedStatus.Measured)} measured, {Count(LedStatus.Uncertain)} uncertain, {Count(LedStatus.Interpolated)} not seen, {Count(LedStatus.Manual)} by hand.",
            $"Speed tested: {tested} of {inst.Devices.Count} devices.")
            + (scanned || HasCamera ? "" : "\nMove it to a phone with a package (Settings), scan there, move it back.");
    }

    [RelayCommand]
    private void OpenShow() => _navigate?.Invoke("Show");

    [RelayCommand]
    private void OpenScan()
    {
        ScanPage.Step = ScanStep.Scan;
        _navigate?.Invoke("Scan");
    }

    /// <summary>Set up more lights: from step 1, with nothing of the run before.</summary>
    [RelayCommand]
    private async Task RestartAsync()
    {
        if (!await LeaveStepAsync(null)) return;
        Reset();
        if (_isCurrent) Enter();
    }

    // ----- Cancel -----

    /// <summary>Stops the step, then ends the wizard. If this run created an installation it asks first whether to
    /// keep it. Devices, timings and an existing installation's scan are never undone.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private async Task CancelAsync()
    {
        if (!await LeaveStepAsync(null)) return;
        if (_createdId == null) End();
        else ConfirmText = $"Keep '{Clip(_createdName ?? "", 40)}' to finish later, or delete it?";
    }

    [RelayCommand]
    private void Keep() => End();

    /// <summary>Deletes the installation this run created, with its stops.</summary>
    [RelayCommand]
    private void Delete()
    {
        if (_createdId is { } id)
            try
            {
                _workspace.DeleteInstallation(id);
                if (_settings.LastInstallationId == id) Share(null);
            }
            catch (Exception e) when (InstallationsViewModel.IsFileError(e))
            {
                Warn("Not saved: " + Reason(e)); // the question stays: Keep still ends the wizard
                return;
            }
        // The Scan screen lets go of what is gone, with the stops and corrections it still holds of it: a step that
        // was slow to stop must not save them later and so bring the installation back.
        ScanPage.Scan.Refresh();
        ScanPage.Correction.Refresh();
        End();
    }

    /// <summary>"Back" of the question: the wizard goes on where it was.</summary>
    [RelayCommand]
    private void Dismiss()
    {
        if (ConfirmText == null) return;
        ConfirmText = null;
        if (_isCurrent) Enter(); // Cancel had stopped the step
    }

    private void End()
    {
        Reset();
        if (_isCurrent) _navigate?.Invoke("Devices"); // not if the user went to another screen while the step was stopping
    }

    /// <summary>Back to step 1, forgetting what this run chose and made. Nothing is deleted here.</summary>
    private void Reset()
    {
        Step = SetupStep.Lights;
        (InstallationId, _createdId, _createdName, _searched, _shape, _ownShape, _nameEdited) = (null, null, null, false, null, null, false);
        _ticks.Clear();
        (ConfirmText, Warning, Summary, FixStatus, IsNew, ExistingChoice) = (null, null, "", null, true, null);
        SetName("");
    }
}
