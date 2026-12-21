using Avalonia.Controls;
using LightShow.App.ViewModels;

namespace LightShow.App.Views;

public partial class MainWindow : Window
{
    private bool _left;

    public MainWindow() => InitializeComponent();

    /// <summary>Closing the window while something is sending to the lights first lets it stop (which switches
    /// the lights off), for at most 5 s, and closes then.</summary>
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_left || e.Cancel || DataContext is not ShellViewModel shell) return;
        if (!shell.CanClose(Close)) // unsaved changes: the shell asks, and closes on a yes
        {
            e.Cancel = true;
            return;
        }
        var leave = shell.ShutdownAsync();
        if (leave.IsCompleted) return;

        e.Cancel = true;
        try { await leave.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { /* closing anyway */ }
        _left = true;
        Close();
    }
}
