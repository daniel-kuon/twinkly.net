using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LightShow.App.ViewModels;

/// <summary>The app frame: the list of screens and the one that is showing.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly StartupInfo _startup;
    private readonly OutputEngine? _output;

    /// <param name="pages">The screens in navigation order (from the service container); the first one shows at the start.</param>
    public ShellViewModel(IEnumerable<PageViewModel> pages, StartupInfo startup, OutputEngine? output = null)
    {
        _output = output;
        _startup = startup;
        startup.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Notice));
        Pages = [.. pages];
        CurrentPage = Pages[0];
    }

    public IReadOnlyList<PageViewModel> Pages { get; }

    /// <summary>Something the user should know whatever screen is showing, e.g. settings that could not be read.</summary>
    public string? Notice => _startup.Notice;

    [ObservableProperty] public partial PageViewModel CurrentPage { get; set; }

    partial void OnCurrentPageChanged(PageViewModel oldValue, PageViewModel newValue)
    {
        _ = oldValue?.LeaveAsync(); // null at the start; not awaited: see PageViewModel.LeaveAsync
        newValue.Entered();
        // The devices screen may have changed the registry since the installations were read.
        (newValue as InstallationsViewModel)?.Refresh();
    }

    /// <summary>The app is closing: the current screen stops what it does and the live output ends, lights off.
    /// Never faults.</summary>
    public Task ShutdownAsync() => Task.WhenAll(CurrentPage.LeaveAsync(), _output?.StopAsync() ?? Task.CompletedTask);

    /// <summary>Shows the screen with this title; an unknown title changes nothing.</summary>
    [RelayCommand]
    private void Navigate(string title)
    {
        if (Pages.FirstOrDefault(p => p.Title == title) is { } page) CurrentPage = page;
    }
}
