using LightShow.App.Pages;
using LightShow.App.Platform;
using LightShow.Effects;

namespace LightShow.App.ViewModels;

/// <summary>The settings screen: units, the workspace folder, and packages that carry projects to another device. Changes to the shared <see cref="AppSettings"/> are saved by <see cref="SettingsService"/>.</summary>
public sealed class SettingsViewModel : PageViewModel
{
    private readonly Workspace _workspace;

    public SettingsViewModel(Workspace workspace, AppSettings settings, IFilePicker? picker = null) : base("Settings")
    {
        _workspace = workspace;
        Packages = new PackageViewModel(workspace, picker);
        Settings = settings;
        settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.DisplayUnit)) OnPropertyChanged(nameof(UsePercent));
        };
    }

    public AppSettings Settings { get; }
    public PackageViewModel Packages { get; }

    public override void Entered() => Packages.Refresh();
    public string WorkspaceFolder => _workspace.Root;

    /// <summary>Coordinates in percent of the bounding box (on) or in meters (off).</summary>
    public bool UsePercent
    {
        get => Settings.DisplayUnit == CoordinateUnit.Percent;
        set => Settings.DisplayUnit = value ? CoordinateUnit.Percent : CoordinateUnit.Meters;
    }
}
