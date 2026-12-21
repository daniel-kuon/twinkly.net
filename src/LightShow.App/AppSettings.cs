using CommunityToolkit.Mvvm.ComponentModel;
using LightShow.Effects;

namespace LightShow.App;

/// <summary>App-wide settings (<c>settings.json</c> in the workspace). One instance is shared by all screens; they watch
/// <see cref="System.ComponentModel.INotifyPropertyChanged.PropertyChanged"/> to follow a change such as the display unit.</summary>
public sealed partial class AppSettings : ObservableObject
{
    /// <summary>File format version, for migrating files saved by older releases. Files without it count as 1.</summary>
    public int Version { get; set; } = CurrentVersion;
    /// <summary>The newest file format this release reads and the one it writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The unit coordinates are shown and entered in. Stored values keep their own unit.</summary>
    [ObservableProperty] public partial CoordinateUnit DisplayUnit { get; set; } = CoordinateUnit.Meters;

    /// <summary>Calibrated audio delay per output device name, in milliseconds. Changing an entry raises no event:
    /// whoever changes it saves the settings.</summary>
    public Dictionary<string, double> AudioLatencyMs { get; set; } = new();

    /// <summary>The output device calibrated last; its delay stands in for a device that was never calibrated.</summary>
    public string? LastCalibratedAudioDevice { get; set; }

    /// <summary>How loud music plays, in percent (0 to 100). Playback only: the analysis never depends on it.</summary>
    [ObservableProperty] public partial double MusicVolume { get; set; } = 100;

    /// <summary>The installation that was open last, to reopen it on start.</summary>
    [ObservableProperty] public partial string? LastInstallationId { get; set; }
}
