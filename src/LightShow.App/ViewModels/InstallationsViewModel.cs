using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightShow.Core;

namespace LightShow.App.ViewModels;

public enum ScanState
{
    /// <summary>No LED has a position yet.</summary>
    Unscanned,
    /// <summary>Scanned, but the devices changed since.</summary>
    NeedsRescan,
    Scanned,
}

/// <summary>A device with a tick box: "belongs to this installation" or "belongs to this group".</summary>
public sealed partial class DeviceChoice(DeviceInfo device, bool isOn, Action<DeviceChoice> changed) : ObservableObject
{
    public DeviceInfo Device => device;
    [ObservableProperty] public partial bool IsOn { get; set; } = isOn;
    partial void OnIsOnChanged(bool value) => changed(this);
}

/// <summary>One named device group of an installation.</summary>
public sealed class DeviceGroupViewModel(InstallationItemViewModel owner, string name) : ObservableObject
{
    /// <summary>Setting an empty name or one another group has changes nothing.</summary>
    public string Name
    {
        get => name;
        set
        {
            string n = NetText.OneLine(value, 64).Trim(); // one short line: what a package takes back
            if (n != name && owner.RenameGroup(name, n))
            {
                name = n;
                owner.SortGroups();
            }

            OnPropertyChanged(); // also after a refused name, so the text box shows the kept one again
        }
    }

    /// <summary>The installation's devices; ticked = in this group.</summary>
    public IReadOnlyList<DeviceChoice> Members { get; } =
        [.. owner.Installation.Devices.Select(d => new DeviceChoice(d, owner.Installation.DeviceGroups[name].Contains(d.Id), c => owner.SetMember(name, c.Device.Id, c.IsOn)))];

    internal string Key => name;
}

/// <summary>One installation on the installations screen. Every change is saved at once.</summary>
public sealed partial class InstallationItemViewModel : ObservableObject
{
    private readonly Workspace _workspace;
    private readonly Action<string?>? _report;

    /// <param name="report">Told when a save fails (the message), and null once a later save went through.</param>
    public InstallationItemViewModel(Workspace workspace, string id, Installation installation, DeviceRegistry registry, Action<string?>? report = null)
    {
        _workspace = workspace;
        _report = report;
        Id = id;
        Installation = installation;

        // Members first, in the installation's own (chain) order, then the other registry devices. A member that was
        // renamed or got a new address in the registry is taken over; one that left the registry stays listed so it
        // can still be removed here.
        var members = installation.Devices.Select(d => registry.Find(d.Id) ?? d).ToList();
        var ids = members.Select(d => d.Id).ToHashSet();
        Devices =
        [
            .. members.Select(d => new DeviceChoice(d, true, _ => ApplyDevices())),
            .. registry.Devices.Where(d => !ids.Contains(d.Id)).Select(d => new DeviceChoice(d, false, _ => ApplyDevices())),
        ];
        // Written only if the registry really says something else about a member; just opening the screen writes nothing.
        if (!members.SequenceEqual(installation.Devices)) ApplyDevices();
        RebuildGroups();
    }

    /// <summary>The file name (without extension) in the workspace's installations folder.</summary>
    public string Id { get; }
    public Installation Installation { get; }

    /// <summary>The last save failed: what is shown here is newer than the file. The next change saves everything;
    /// leaving the screen reads the file again.</summary>
    [ObservableProperty] public partial bool Unsaved { get; private set; }

    /// <summary>Setting an empty name changes nothing.</summary>
    public string Name
    {
        get => Installation.Name;
        set
        {
            string n = (value ?? "").Trim();
            if (n.Length > 0 && n != Installation.Name)
            {
                Installation.Name = n;
                Save();
            }

            OnPropertyChanged();
        }
    }

    /// <summary>Every known device; ticked = part of this installation.</summary>
    public IReadOnlyList<DeviceChoice> Devices { get; }
    public ObservableCollection<DeviceGroupViewModel> Groups { get; } = [];

    public ScanState ScanState => InstallationsViewModel.StateOf(Installation);

    public string ScanStateText => ScanState switch
    {
        ScanState.Unscanned => Installation.Devices.Count == 0 ? "No devices yet" : "Not scanned",
        ScanState.NeedsRescan => "Devices changed, needs a rescan",
        _ => $"Scanned, {Installation.Leds.Count(l => l.Status == LedStatus.Uncertain)} uncertain",
    };

    [RelayCommand]
    private void AddGroup()
    {
        int n = 1;
        while (Installation.DeviceGroups.ContainsKey($"Group {n}")) n++;
        Installation.DeviceGroups[$"Group {n}"] = [];
        Save();
        RebuildGroups();
    }

    [RelayCommand]
    private void RemoveGroup(DeviceGroupViewModel group)
    {
        Installation.DeviceGroups.Remove(group.Key);
        Save();
        Groups.Remove(group);
    }

    internal bool RenameGroup(string from, string to)
    {
        if (to.Length == 0 || Installation.DeviceGroups.ContainsKey(to)) return false;
        Installation.DeviceGroups.Remove(from, out var ids);
        Installation.DeviceGroups[to] = ids!;
        Save();
        return true;
    }

    /// <summary>Puts the groups back in name order, moving them (not rebuilding: one of them is being edited).</summary>
    internal void SortGroups()
    {
        var sorted = Groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < sorted.Count; i++)
            if (Groups.IndexOf(sorted[i]) is var j && j != i) Groups.Move(j, i);
    }

    internal void SetMember(string group, string deviceId, bool member)
    {
        var ids = Installation.DeviceGroups[group];
        ids.Remove(deviceId);
        if (member) ids.Add(deviceId);
        Save();
    }

    /// <summary>Makes the installation consist of the ticked devices: members keep their order, newly ticked ones go
    /// to the end. LEDs of devices that stay keep their position; new ones start unscanned; groups lose devices that
    /// left. A changed device set drops the camera calibration and sets <see cref="Installation.NeedsRescan"/>.</summary>
    private void ApplyDevices()
    {
        var devices = Devices.Where(c => c.IsOn).Select(c => c.Device).ToList();
        bool sameLeds = devices.Select(d => (d.Id, d.PixelCount)).SequenceEqual(Installation.Devices.Select(d => (d.Id, d.PixelCount)));
        Installation.Devices = devices;
        if (!sameLeds)
        {
            var old = Installation.Leds.ToDictionary(l => l.Ref);
            Installation.Leds =
            [
                .. devices.SelectMany(d => Enumerable.Range(0, d.PixelCount).Select(i => new LedRef(d.Id, i)))
                    .Select(r => old.GetValueOrDefault(r) ?? new Led { Ref = r, Status = LedStatus.Uncertain }),
            ];
            Installation.Calibration = null;
            Installation.NeedsRescan = true;
            var ids = devices.Select(d => d.Id).ToHashSet();
            foreach (var group in Installation.DeviceGroups.Values) group.RemoveAll(id => !ids.Contains(id));
        }

        Save();
        RebuildGroups();
        OnPropertyChanged(nameof(ScanState));
        OnPropertyChanged(nameof(ScanStateText));
    }

    private void RebuildGroups()
    {
        Groups.Clear();
        foreach (string name in Installation.DeviceGroups.Keys.Order(StringComparer.OrdinalIgnoreCase))
            Groups.Add(new DeviceGroupViewModel(this, name));
    }

    /// <summary>A failed save does not throw into the UI: it is reported and the installation marked <see cref="Unsaved"/>.</summary>
    private void Save()
    {
        try { _workspace.SaveInstallation(Id, Installation); }
        catch (Exception e) when (InstallationsViewModel.IsFileError(e))
        {
            Unsaved = true;
            _report?.Invoke($"'{Installation.Name}' could not be saved; the change is lost when this screen is left unless a later change saves. {e.Message}");
            return;
        }

        if (!Unsaved) return;
        Unsaved = false;
        _report?.Invoke(null);
    }
}

/// <summary>The installations screen: named sets of registry devices, each with its own scan and device groups.
/// Nothing here throws a file error into the UI; they end up in <see cref="Notice"/>.</summary>
public sealed partial class InstallationsViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly Action? _openScan;
    private DeviceRegistry _registry = new();
    private List<string>? _loading; // collects the problems while Refresh runs

    /// <param name="openScan">Shows the scan screen; the installation to scan is <see cref="AppSettings.LastInstallationId"/>.</param>
    public InstallationsViewModel(Workspace workspace, AppSettings settings, Action? openScan = null) : base("Installations", "Setup")
    {
        _workspace = workspace;
        _settings = settings;
        _openScan = openScan;
        Refresh();
    }

    public ObservableCollection<InstallationItemViewModel> Items { get; } = [];

    /// <summary>What could not be read or saved, or null.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DuplicateCommand), nameof(DeleteCommand), nameof(OpenScanCommand))]
    public partial InstallationItemViewModel? Selected { get; set; }

    /// <summary>Reads the installations and the device registry again (the devices screen may have changed it).
    /// Changes that could not be saved are dropped: afterwards the screen shows what is in the files.</summary>
    public void Refresh()
    {
        string? selected = Selected?.Id;
        var problems = _loading = [];
        try
        {
            Items.Clear();
            // Without a readable registry the installations still show, with the devices they were saved with.
            _registry = Read("The device list", _workspace.LoadRegistry) ?? new DeviceRegistry();
            foreach (string id in Read("The installations folder", _workspace.InstallationIds) ?? [])
                if (Read($"'{id}'", () => _workspace.LoadInstallation(id)) is { } installation)
                    Items.Add(new InstallationItemViewModel(_workspace, id, installation, _registry, Report));
        }
        finally { _loading = null; }

        Notice = problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
        Selected = Items.FirstOrDefault(i => i.Id == selected);
    }

    [RelayCommand]
    private void Create()
    {
        string id = NewId();
        var installation = new Installation { Name = "New installation" };
        if (Try("The new installation could not be saved.", () => _workspace.SaveInstallation(id, installation))) Show(id, installation);
    }

    /// <summary>A full copy (devices, LED positions, groups, calibration) under a new id.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Duplicate()
    {
        // Through the file, so the copy shares nothing with the original and nothing is forgotten.
        string id = NewId();
        var source = Selected!.Installation;
        string name = source.Name;
        Installation? copy = null;
        bool ok = Try("The copy could not be saved.", () =>
        {
            source.Name = name + " copy";
            try { _workspace.SaveInstallation(id, source); }
            finally { source.Name = name; }
            copy = _workspace.LoadInstallation(id);
        });
        if (ok) Show(id, copy!);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Delete()
    {
        var item = Selected!;
        if (!Try($"'{item.Name}' could not be deleted.", () => _workspace.DeleteInstallation(item.Id))) return;
        Items.Remove(item);
        Selected = null;
        if (_settings.LastInstallationId == item.Id) Try("The settings could not be saved.", () => _settings.LastInstallationId = null);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void OpenScan()
    {
        Try("The settings could not be saved.", () => _settings.LastInstallationId = Selected!.Id); // settings save on change
        _openScan?.Invoke();
    }

    private bool HasSelection => Selected != null;

    private void Show(string id, Installation installation)
    {
        var item = new InstallationItemViewModel(_workspace, id, installation, _registry, Report);
        Items.Add(item);
        Selected = item;
    }

    /// <summary>Whether the installation has a scan, and whether that scan still fits its devices.</summary>
    internal static ScanState StateOf(Installation installation) =>
        // An LED the scan placed has a confidence above zero; a hand-placed one is Manual.
        !installation.Leds.Any(l => l.Confidence > 0 || l.Status == LedStatus.Manual) ? ScanState.Unscanned
        : installation.NeedsRescan ? ScanState.NeedsRescan
        : ScanState.Scanned;

    /// <summary>The errors a file operation fails with for reasons outside the program (disk, rights, damaged file).</summary>
    internal static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException;

    private void Report(string? message)
    {
        if (_loading == null) Notice = message;
        else if (message != null) _loading.Add(message);
    }

    private bool Try(string failure, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e) when (IsFileError(e))
        {
            Report($"{failure} {e.Message}");
            return false;
        }
    }

    private T? Read<T>(string what, Func<T> read) where T : class
    {
        T? result = null;
        Try($"{what} could not be read.", () => result = read());
        return result;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
}
