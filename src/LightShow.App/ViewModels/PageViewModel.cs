using CommunityToolkit.Mvvm.ComponentModel;

namespace LightShow.App.ViewModels;

/// <summary>One screen of the shell. A screen that is not built yet is a plain <see cref="PageViewModel"/> and shows a placeholder.</summary>
public class PageViewModel(string title) : ObservableObject
{
    /// <summary>Shown in the navigation; also what <see cref="ShellViewModel.NavigateCommand"/> takes.</summary>
    public string Title => title;

    /// <summary>The screen is being shown: read again what other screens may have changed.</summary>
    public virtual void Entered() { }

    /// <summary>The user moved to another screen: stop what must not go on unseen (output to the lights).
    /// The shell enters the next screen when the task is done; it should not fault.</summary>
    public virtual Task LeaveAsync() => Task.CompletedTask;
}
