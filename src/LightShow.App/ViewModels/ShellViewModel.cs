using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LightShow.App.ViewModels;

/// <summary>The app frame: the list of screens and the one that is showing.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    /// <param name="notice">Something the user should know about the start, e.g. settings that could not be read.</param>
    public ShellViewModel(Workspace workspace, AppSettings settings, string? notice = null)
    {
        Notice = notice;
        Pages =
        [
            new PageViewModel("Devices"), new InstallationsViewModel(workspace, settings, () => Navigate("Scan")), new PageViewModel("Scan"),
            new PageViewModel("Effects"), new PageViewModel("Timeline"), new PageViewModel("Music"),
            new SettingsViewModel(workspace, settings),
        ];
        CurrentPage = Pages[0];
    }

    public IReadOnlyList<PageViewModel> Pages { get; }
    public string? Notice { get; }

    [ObservableProperty] public partial PageViewModel CurrentPage { get; set; }

    // The devices screen may have changed the registry since the installations were read.
    partial void OnCurrentPageChanged(PageViewModel value) => (value as InstallationsViewModel)?.Refresh();

    /// <summary>Shows the screen with this title; an unknown title changes nothing.</summary>
    [RelayCommand]
    private void Navigate(string title)
    {
        if (Pages.FirstOrDefault(p => p.Title == title) is { } page) CurrentPage = page;
    }
}
