using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LightShow.App.Controls;
using LightShow.App.Pages;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;

namespace LightShow.App.Tests;

/// <summary>The bar above every screen (installation, show file, lights state), the shared styles and the "?" help marker.</summary>
public sealed class TopBarTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-topbar-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _ws;
    private readonly AppSettings _settings = new();

    public TopBarTests()
    {
        _ws = Workspace.Open(_root);
        foreach (string id in (string[])["a", "b"])
        {
            var inst = Installation.CreateUnscanned([new DeviceInfo("dev-" + id, "virtual", "x", "Lights " + id, 8, ColorFormat.Rgb)]);
            inst.Name = id.ToUpperInvariant();
            _ws.SaveInstallation(id, inst);
        }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private (Window Window, ShellViewModel Shell) Show()
    {
        var shell = TestShell.Create(_ws, _settings);
        var window = new Window { Width = 1300, Height = 800, Content = new MainView { DataContext = shell } };
        window.Show();
        return (window, shell);
    }

    private static List<ComboBox> InstallationPickers(Window window) =>
        [.. window.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsEffectivelyVisible && c.ItemsSource is IEnumerable<InstallationChoice>)];

    [Fact]
    public void Pick_prefers_the_shared_selection_then_the_current_then_the_first()
    {
        InstallationChoice a = new("a", "A"), b = new("b", "B");
        Assert.Equal(b, InstallationChoice.Pick([a, b], shared: "b", current: "a"));
        Assert.Equal(a, InstallationChoice.Pick([a, b], shared: "gone", current: "a"));
        Assert.Equal(a, InstallationChoice.Pick([a, b], shared: null, current: null));
        Assert.Null(InstallationChoice.Pick([], "a", "a"));
    }

    [AvaloniaFact]
    public void The_installation_picked_in_the_top_bar_is_the_one_every_screen_uses()
    {
        var shell = TestShell.Create(_ws, _settings);
        shell.NavigateCommand.Execute("Scan");
        shell.InstallationPage!.Selected = shell.InstallationPage.Installations.Single(i => i.Id == "b");
        Assert.Equal("b", _settings.LastInstallationId);
        shell.NavigateCommand.Execute("Bake");
        Assert.Equal("b", shell.InstallationPage!.Selected!.Id);
        _ws.DeleteInstallation("b"); // as the Installations screen does: falls back to the first
        shell.NavigateCommand.Execute("Show");
        Assert.Equal("a", shell.InstallationPage!.Selected!.Id);
        Assert.Equal("a", _settings.LastInstallationId); // and the next screens follow
        shell.NavigateCommand.Execute("Devices");
        Assert.Null(shell.InstallationPage);
    }

    [AvaloniaFact]
    public void Each_screen_shows_one_installation_picker_the_top_bars()
    {
        var (window, shell) = Show();
        var scanPage = shell.Pages.OfType<ScanPageViewModel>().Single();
        foreach (var (title, step) in ((string, ScanStep)[])[("Scan", ScanStep.Scan), ("Scan", ScanStep.Correct), ("Show", default), ("Bake", default)])
        {
            shell.NavigateCommand.Execute(title);
            if (title == "Scan") scanPage.Step = step;
            Dispatcher.UIThread.RunJobs();
            var picker = Assert.Single(InstallationPickers(window));
            Assert.Equal("InstallationPicker", picker.Name);
            Assert.NotNull(shell.InstallationPage!.Selected);
            Assert.Equal(shell.InstallationPage.Selected, picker.SelectedItem);
        }
        shell.NavigateCommand.Execute("Devices");
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(InstallationPickers(window));
    }

    [AvaloniaFact]
    public void The_picker_moves_between_screens_without_changing_what_they_have_selected()
    {
        var (window, shell) = Show();
        var scan = shell.Pages.OfType<ScanPageViewModel>().Single().Scan;
        var effects = shell.ShowPage!.Effects;
        ComboBox Picker() => window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "InstallationPicker");
        void Go(string title)
        {
            shell.NavigateCommand.Execute(title);
            Dispatcher.UIThread.RunJobs();
        }

        Go("Scan");
        Assert.Equal("a", scan.Selected!.Id);
        Go("Devices"); // a screen without an installation: the picker is hidden and must not clear the one before
        Assert.False(Picker().IsEffectivelyVisible);
        Assert.Equal("a", scan.Selected!.Id);

        _settings.LastInstallationId = "b"; // as the Installations screen's Scan button does
        Go("Show"); // from a screen that has "a" to one that takes "b"
        Assert.Equal("b", effects.Selected!.Id);
        Assert.Equal("b", shell.ShowPage.Timeline.Selected!.Id); // both parts of the Show screen
        Assert.Equal(effects.Selected, Picker().SelectedItem);
        Assert.Equal("a", scan.Selected!.Id); // untouched until it is entered

        // Picked in the bar: the screen and the shared selection follow.
        Picker().SelectedItem = effects.Installations.Single(i => i.Id == "a");
        Assert.Equal("a", effects.Selected!.Id);
        Assert.Equal("a", shell.ShowPage.Timeline.Selected!.Id);
        Assert.Equal("a", _settings.LastInstallationId);
        Go("Bake");
        Assert.Equal("a", shell.InstallationPage!.Selected!.Id);
        Assert.Equal(shell.InstallationPage.Selected, Picker().SelectedItem);
    }

    [AvaloniaFact]
    public void The_show_file_shows_on_the_show_screens_and_bake_only()
    {
        var (window, shell) = Show();
        var showFile = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "ShowFile");
        foreach (var (title, shown) in (ValueTuple<string, bool>[])[("Show", true), ("Bake", true), ("Devices", false), ("Scan", false), ("Settings", false)])
        {
            shell.NavigateCommand.Execute(title);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(shown, shell.HasShowFile);
            Assert.Equal(shown, showFile.IsEffectivelyVisible);
        }
    }

    [AvaloniaFact]
    public async Task The_show_file_in_the_top_bar_saves_and_opens_the_show_of_every_show_screen()
    {
        var (window, shell) = Show();
        var timeline = shell.ShowPage!.Timeline;
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();
        var bar = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "ShowFile");
        Button Named(string text) => bar.Children.OfType<Button>().Single(b => b.Content as string == text);

        bar.Children.OfType<TextBox>().Single().Text = "Kept";
        timeline.AddTrackCommand.Execute(null);
        Named("Save").Command!.Execute(null);
        Assert.Equal(["Kept"], _ws.ShowNames());
        Assert.Equal(2, _ws.LoadShow("Kept").Timelines[0].Tracks.Count);

        Named("New").Command!.Execute(null);
        Assert.Single(timeline.Tracks);
        shell.NavigateCommand.Execute("Bake"); // the saved shows are read again for the bar
        Dispatcher.UIThread.RunJobs();
        var saved = bar.Children.OfType<ComboBox>().Single();
        Assert.Equal(["Kept"], saved.ItemsSource!.Cast<string>());
        saved.SelectedItem = "Kept";
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)Named("Open").Command!).ExecuteAsync(null);
        Assert.Equal("Kept", shell.Document!.Name);
        Assert.Equal(2, timeline.Tracks.Count);
    }

    [AvaloniaFact]
    public async Task What_save_and_open_did_or_why_they_failed_shows_in_the_top_bar_on_every_show_screen()
    {
        var (window, shell) = Show();
        shell.NavigateCommand.Execute("Show");
        Dispatcher.UIThread.RunJobs();
        var bar = window.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "ShowFile");
        Button Named(string text) => bar.Children.OfType<Button>().Single(b => b.Content as string == text);
        TextBlock Line(string name) => window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == name);
        var name = bar.Children.OfType<TextBox>().Single();
        Assert.False(Line("ShowFileStatus").IsEffectivelyVisible);
        Assert.False(Line("ShowFileError").IsEffectivelyVisible);

        name.Text = "a/b"; // not a file name: the save fails
        Named("Save").Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Line("ShowFileError").IsEffectivelyVisible);
        Assert.Contains("cannot be used as a file name", Line("ShowFileError").Text);
        Assert.Contains("error", Line("ShowFileError").Classes);
        Assert.False(Line("ShowFileStatus").IsEffectivelyVisible);
        Assert.Empty(_ws.ShowNames());

        name.Text = "Fine";
        Named("Save").Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Line("ShowFileError").IsEffectivelyVisible);
        Assert.True(Line("ShowFileStatus").IsEffectivelyVisible);
        Assert.Equal("Saved 'Fine'.", Line("ShowFileStatus").Text);
        Assert.Contains("hint", Line("ShowFileStatus").Classes);

        // A saved show that cannot be read: the open one stays, and the bar says why.
        File.WriteAllText(Path.Combine(_ws.ShowsFolder, "Broken.show.json"), "junk");
        shell.NavigateCommand.Execute("Bake");
        Dispatcher.UIThread.RunJobs();
        bar.Children.OfType<ComboBox>().Single().SelectedItem = "Broken";
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)Named("Open").Command!).ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Fine", shell.Document!.Name);
        Assert.True(Line("ShowFileError").IsEffectivelyVisible);
        Assert.False(string.IsNullOrWhiteSpace(Line("ShowFileError").Text));
        Assert.False(Line("ShowFileStatus").IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Reading_the_installations_again_leaves_a_correction_that_is_not_saved_alone()
    {
        var (window, shell) = Show();
        var page = shell.Pages.OfType<ScanPageViewModel>().Single();
        var correct = page.Correction;
        page.Step = ScanStep.Correct;
        shell.NavigateCommand.Execute("Scan");
        Dispatcher.UIThread.RunJobs();
        var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "InstallationPicker");
        correct.SelectedIndex = 3;
        correct.MarkCorrectCommand.Execute(null);
        Assert.True(correct.IsDirty, correct.Status);
        int selections = 0;
        correct.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(correct.Selected)) selections++; };

        correct.Refresh(); // the picker is bound to the list that is read again
        Dispatcher.UIThread.RunJobs();

        Assert.True(correct.IsDirty);
        Assert.Equal(0, selections);
        Assert.Equal(3, correct.SelectedIndex);
        Assert.Equal(correct.Selected, picker.SelectedItem);

        // Another installation appears: the list changes in place and the selection stays.
        var c = Installation.CreateUnscanned([new DeviceInfo("dev-c", "virtual", "x", "Lights c", 8, ColorFormat.Rgb)]);
        c.Name = "C";
        _ws.SaveInstallation("c", c);
        correct.Refresh();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["a", "b", "c"], correct.Installations.Select(i => i.Id));
        Assert.True(correct.IsDirty);
        Assert.Equal(0, selections);
        Assert.Equal(correct.Selected, picker.SelectedItem);
    }

    [AvaloniaFact]
    public void Help_shows_bold_runs_in_its_tooltip_and_opens_on_press()
    {
        var help = new Help { Text = "Drag **a clip** to move it.\nSecond line." };
        var tip = Assert.IsType<TextBlock>(ToolTip.GetTip(help));
        Assert.Equal(320, tip.MaxWidth);
        Assert.Equal(TextWrapping.Wrap, tip.TextWrapping);
        var runs = tip.Inlines!.OfType<Run>().ToList();
        Assert.Equal(["Drag ", "a clip", " to move it.", "Second line."], runs.Select(r => r.Text));
        Assert.Equal(FontWeight.Bold, runs[1].FontWeight);
        Assert.NotEqual(FontWeight.Bold, runs[0].FontWeight);
        Assert.IsType<LineBreak>(tip.Inlines![3]);

        // shown in a window: a click opens the tooltip (touch has no hover) and it stays until a press elsewhere
        var other = new Button { Content = "Other", Margin = new Thickness(0, 40, 0, 0) };
        var window = new Window { Width = 300, Height = 200, Content = new StackPanel { Children = { help, other } } };
        window.Show();
        Assert.Equal(new Size(18, 18), help.Bounds.Size); // the "help" class of App.axaml
        var center = help.TranslatePoint(new Point(help.Bounds.Width / 2, help.Bounds.Height / 2), window)!.Value;
        Assert.False(ToolTip.GetIsOpen(help));
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Assert.True(ToolTip.GetIsOpen(help));
        window.MouseDown(center, MouseButton.Left); // again: it does not toggle shut
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(ToolTip.GetIsOpen(help));
        window.MouseMove(new Point(250, 150)); // the pointer leaving does not close what a click opened
        Dispatcher.UIThread.RunJobs();
        Assert.True(ToolTip.GetIsOpen(help));

        var elsewhere = other.TranslatePoint(new Point(5, 5), window)!.Value;
        window.MouseDown(elsewhere, MouseButton.Left);
        window.MouseUp(elsewhere, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.False(ToolTip.GetIsOpen(help));

        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Assert.True(ToolTip.GetIsOpen(help));
        other.Focus(); // the keyboard moved on
        Dispatcher.UIThread.RunJobs();
        Assert.False(ToolTip.GetIsOpen(help));

        help.Text = null;
        Assert.Null(ToolTip.GetTip(help));
    }

    [AvaloniaFact]
    public void Hints_get_the_secondary_color_and_a_max_width()
    {
        TextBlock hint = new() { Classes = { "hint" }, Text = "hint" }, plain = new() { Text = "plain" };
        var window = new Window { Content = new StackPanel { Children = { hint, plain } } };
        window.Show();
        Assert.Equal(420, hint.MaxWidth);
        Assert.Equal(TextWrapping.Wrap, hint.TextWrapping);
        Assert.NotEqual((plain.Foreground as ISolidColorBrush)?.Color, (hint.Foreground as ISolidColorBrush)?.Color);
    }

    [Fact]
    public void Views_keep_no_copies_of_the_shared_styles() => Assert.Empty(CopiedStyles());

    private static List<string> CopiedStyles([CallerFilePath] string here = "")
    {
        string app = Path.Combine(Path.GetDirectoryName(here)!, "..", "LightShow.App");
        Assert.True(File.Exists(Path.Combine(app, "App.axaml")), app);
        string[] shared = ["Selector=\"TextBlock.h\"", "Selector=\"TextBlock.hint\"", "Selector=\"TextBlock.error\""];
        return [.. Directory.EnumerateFiles(app, "*.axaml", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "App.axaml" && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .Where(f => shared.Any(File.ReadAllText(f).Contains))
            .Select(f => Path.GetFileName(f))];
    }

    [Fact]
    public async Task The_lights_state_follows_the_live_output()
    {
        var device = new VirtualDevice("dev-a", 8);
        var engine = new OutputEngine(new DeviceSession((_, _) => device), post: a => a());
        var effects = new EffectTestViewModel(_ws, _settings, engine, post: a => a());
        var shell = new ShellViewModel([effects], new StartupInfo(), engine);
        var raised = new List<string?>();
        shell.PropertyChanged += (_, e) => { lock (raised) raised.Add(e.PropertyName); };
        Assert.False(shell.LightsOn);
        Assert.Equal("Lights off", shell.LightsText);

        await effects.PlayCommand.ExecuteAsync(null);
        Assert.True(effects.IsPlaying, effects.Status);
        Assert.True(shell.LightsOn);
        Assert.Equal("Lights on", shell.LightsText);
        lock (raised) Assert.Contains(nameof(ShellViewModel.LightsText), raised);

        lock (raised) raised.Clear();
        await effects.StopCommand.ExecuteAsync(null);
        Assert.False(shell.LightsOn);
        Assert.Equal("Lights off", shell.LightsText);
        lock (raised) Assert.Contains(nameof(ShellViewModel.LightsText), raised);
        Assert.True(device.IsOff);
    }
}
