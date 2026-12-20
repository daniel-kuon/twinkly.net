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
            string n = (value ?? "").Trim();
            if (n != name && owner.RenameGroup(name, n)) name = n;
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

    public InstallationItemViewModel(Workspace workspace, string id, Installation installation, DeviceRegistry registry)
    {
        _workspace = workspace;
        Id = id;
        Installation = installation;

        // A device that was renamed or got a new address in the registry is taken over; one that left the registry
        // stays listed (after the registry ones) so it can still be removed here.
        var known = registry.Devices.Concat(installation.Devices.Where(d => registry.Find(d.Id) == null)).ToList();
        var member = installation.Devices.Select(d => d.Id).ToHashSet();
        Devices = [.. known.Select(d => new DeviceChoice(d, member.Contains(d.Id), _ => ApplyDevices()))];
        var current = known.Where(d => member.Contains(d.Id)).ToList();
        if (!current.SequenceEqual(installation.Devices)) ApplyDevices();
        RebuildGroups();
    }

    /// <summary>The file name (without extension) in the workspace's installations folder.</summary>
    public string Id { get; }
    public Installation Installation { get; }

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

    public ScanState ScanState
    {
        get
        {
            // An LED the scan placed has a confidence above zero; a hand-placed one is Manual.
            int placed = Installation.Leds.Count(l => l.Confidence > 0 || l.Status == LedStatus.Manual);
            if (placed == 0) return ScanState.Unscanned;
            // ponytail: a wall-mode installation that only lost a device still reads "Scanned" (wall mode has no
            // calibration to clear, and the rest is still right). A "needs rescan" flag in Installation would cover it.
            return placed < Installation.Leds.Count || (Installation.Mode == ScanMode.Tree3D && Installation.Calibration == null)
                ? ScanState.NeedsRescan
                : ScanState.Scanned;
        }
    }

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

    internal void SetMember(string group, string deviceId, bool member)
    {
        var ids = Installation.DeviceGroups[group];
        ids.Remove(deviceId);
        if (member) ids.Add(deviceId);
        Save();
    }

    /// <summary>Makes the installation consist of the ticked devices. LEDs of devices that stay keep their position;
    /// new ones start unscanned; groups lose devices that left. A changed device set drops the camera calibration,
    /// which is what marks the installation as needing a rescan.</summary>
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

    private void Save() => _workspace.SaveInstallation(Id, Installation);
}

/// <summary>The installations screen: named sets of registry devices, each with its own scan and device groups.</summary>
public sealed partial class InstallationsViewModel : PageViewModel
{
    private readonly Workspace _workspace;
    private readonly AppSettings _settings;
    private readonly Action? _openScan;

    /// <param name="openScan">Shows the scan screen; the installation to scan is <see cref="AppSettings.LastInstallationId"/>.</param>
    public InstallationsViewModel(Workspace workspace, AppSettings settings, Action? openScan = null) : base("Installations")
    {
        _workspace = workspace;
        _settings = settings;
        _openScan = openScan;
        Refresh();
    }

    public ObservableCollection<InstallationItemViewModel> Items { get; } = [];

    /// <summary>Files that could not be read, or null.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DuplicateCommand), nameof(DeleteCommand), nameof(OpenScanCommand))]
    public partial InstallationItemViewModel? Selected { get; set; }

    /// <summary>Reads the installations and the device registry again (the devices screen may have changed it).</summary>
    public void Refresh()
    {
        string? selected = Selected?.Id;
        var registry = _workspace.LoadRegistry();
        var problems = new List<string>();
        Items.Clear();
        foreach (string id in _workspace.InstallationIds())
        {
            try { Items.Add(new InstallationItemViewModel(_workspace, id, _workspace.LoadInstallation(id), registry)); }
            catch (Exception e) when (e is InvalidDataException or IOException) { problems.Add($"'{id}' could not be read: {e.Message}"); }
        }

        Notice = problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
        Selected = Items.FirstOrDefault(i => i.Id == selected);
    }

    [RelayCommand]
    private void Create() => Add(new Installation { Name = "New installation" });

    /// <summary>A full copy (devices, LED positions, groups, calibration) under a new id.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Duplicate()
    {
        // Through the file, so the copy shares nothing with the original and nothing is forgotten.
        string id = NewId();
        _workspace.SaveInstallation(id, Selected!.Installation);
        var copy = _workspace.LoadInstallation(id);
        copy.Name = Selected.Name + " copy";
        Add(copy, id);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Delete()
    {
        var item = Selected!;
        _workspace.DeleteInstallation(item.Id);
        if (_settings.LastInstallationId == item.Id) _settings.LastInstallationId = null;
        Items.Remove(item);
        Selected = null;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void OpenScan()
    {
        _settings.LastInstallationId = Selected!.Id;
        _openScan?.Invoke();
    }

    private bool HasSelection => Selected != null;

    private void Add(Installation installation, string? id = null)
    {
        id ??= NewId();
        _workspace.SaveInstallation(id, installation);
        var item = new InstallationItemViewModel(_workspace, id, installation, _workspace.LoadRegistry());
        Items.Add(item);
        Selected = item;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");
}
