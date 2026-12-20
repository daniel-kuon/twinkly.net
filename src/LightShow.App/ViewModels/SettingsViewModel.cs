using LightShow.Effects;

namespace LightShow.App.ViewModels;

/// <summary>The settings screen. Every change to the shared <see cref="AppSettings"/> is saved at once.</summary>
public sealed class SettingsViewModel : PageViewModel
{
    private readonly Workspace _workspace;

    public SettingsViewModel(Workspace workspace, AppSettings settings) : base("Settings")
    {
        _workspace = workspace;
        Settings = settings;
        settings.PropertyChanged += (_, e) =>
        {
            workspace.SaveSettings(settings);
            if (e.PropertyName == nameof(AppSettings.DisplayUnit)) OnPropertyChanged(nameof(UsePercent));
        };
    }

    public AppSettings Settings { get; }
    public string WorkspaceFolder => _workspace.Root;

    /// <summary>Coordinates in percent of the bounding box (on) or in meters (off).</summary>
    public bool UsePercent
    {
        get => Settings.DisplayUnit == CoordinateUnit.Percent;
        set => Settings.DisplayUnit = value ? CoordinateUnit.Percent : CoordinateUnit.Meters;
    }
}
