using CommunityToolkit.Mvvm.ComponentModel;

namespace LightShow.App.ViewModels;

/// <summary>One screen of the shell. A screen that is not built yet is a plain <see cref="PageViewModel"/> and shows a placeholder.</summary>
public class PageViewModel(string title) : ObservableObject
{
    /// <summary>Shown in the navigation; also what <see cref="ShellViewModel.NavigateCommand"/> takes.</summary>
    public string Title => title;
}
