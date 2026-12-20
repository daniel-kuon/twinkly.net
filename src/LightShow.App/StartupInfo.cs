using CommunityToolkit.Mvvm.ComponentModel;

namespace LightShow.App;

/// <summary>What the user should know about the app as a whole: trouble at the start (settings that could not be read)
/// or later (settings that could not be saved). The shell shows it above every screen.</summary>
public sealed partial class StartupInfo : ObservableObject
{
    [ObservableProperty] public partial string? Notice { get; set; }
}
