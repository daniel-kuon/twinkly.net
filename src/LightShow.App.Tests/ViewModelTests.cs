using LightShow.App.ViewModels;
using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class ViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-vm-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private ShellViewModel Shell() => App.CreateShell(Workspace.Open(_root), new AppSettings());

    [Fact]
    public void Shell_lists_the_screens_in_groups_and_starts_on_devices()
    {
        var shell = Shell();
        Assert.Equal(["Devices", "Installations", "Scan", "Show", "Bake", "Backup", "Settings"], shell.Pages.Select(p => p.Title));
        Assert.Equal(["Setup", null, null, null, "Output", null, null], shell.Pages.Select(p => p.GroupHeader));
        Assert.Equal("Devices", shell.CurrentPage.Title);
    }

    [Fact]
    public void Navigating_switches_the_current_page_and_raises_change()
    {
        var shell = Shell();
        var raised = new List<string?>();
        shell.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        shell.NavigateCommand.Execute("Settings");

        Assert.IsType<SettingsViewModel>(shell.CurrentPage);
        Assert.Contains(nameof(ShellViewModel.CurrentPage), raised);
    }

    [Fact]
    public void Navigating_to_an_unknown_screen_stays_where_it_is()
    {
        var shell = Shell();
        shell.NavigateCommand.Execute("Nope");
        Assert.Equal("Devices", shell.CurrentPage.Title);
    }

    [Fact]
    public void Unit_toggle_raises_change_on_the_shared_settings_and_is_saved()
    {
        var ws = Workspace.Open(_root);
        var settings = new SettingsService(ws, new StartupInfo()).Settings;
        var vm = new SettingsViewModel(ws, settings);
        var raised = new List<string?>();
        settings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.UsePercent = true;

        Assert.Equal(CoordinateUnit.Percent, settings.DisplayUnit);
        Assert.Contains(nameof(AppSettings.DisplayUnit), raised);
        Assert.Equal(CoordinateUnit.Percent, ws.LoadSettings().DisplayUnit);

        vm.UsePercent = false;
        Assert.Equal(CoordinateUnit.Meters, ws.LoadSettings().DisplayUnit);
    }
}
