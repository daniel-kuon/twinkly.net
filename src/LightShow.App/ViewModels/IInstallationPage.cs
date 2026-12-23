using System.Collections.ObjectModel;
using LightShow.App.Pages;

namespace LightShow.App.ViewModels;

/// <summary>A screen that works on one installation. The top bar shows its list and selection; what is picked there
/// is shared by all such screens through <see cref="AppSettings.LastInstallationId"/>.</summary>
public interface IInstallationPage
{
    ObservableCollection<InstallationChoice> Installations { get; }
    InstallationChoice? Selected { get; set; }
}
