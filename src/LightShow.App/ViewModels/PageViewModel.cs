using CommunityToolkit.Mvvm.ComponentModel;

namespace LightShow.App.ViewModels;

/// <summary>One screen of the shell. A screen that is not built yet is a plain <see cref="PageViewModel"/> and shows a placeholder.</summary>
/// <param name="group">The navigation group the screen is listed under; a screen without one stands for itself.</param>
public class PageViewModel(string title, string? group = null) : ObservableObject
{
    /// <summary>Shown in the navigation; also what <see cref="ShellViewModel.NavigateCommand"/> takes.</summary>
    public string Title => title;

    public string Group => group ?? title;

    /// <summary>The group's name, on the first screen of a group: the navigation shows it above the title.</summary>
    public string? GroupHeader { get; internal set; }

    /// <summary>The screen is being shown: read again what other screens may have changed.</summary>
    public virtual void Entered() { }

    /// <summary>The user moved to another screen: stop what must not go on unseen (output to the lights).
    /// The shell enters the next screen when the task is done; it should not fault.</summary>
    public virtual Task LeaveAsync() => Task.CompletedTask;

    /// <summary>The app may end without another word (Android stops it, or it crashes): save at once what the screen
    /// holds only in memory. Nothing is stopped and nothing is asked.</summary>
    public virtual void SaveNow() { }
}
