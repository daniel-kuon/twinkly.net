using System.Numerics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using LightShow.App.ViewModels;
using LightShow.App.Views;
using LightShow.Core;

namespace LightShow.App.Tests;

public sealed class InstallationsViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-inst-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _ws;
    private readonly AppSettings _settings = new();
    private static readonly DeviceInfo A = new("aa", "twinkly", "10.0.0.1", "Left", 3, ColorFormat.Rgb);
    private static readonly DeviceInfo B = new("bb", "twinkly", "10.0.0.2", "Right", 2, ColorFormat.Rgb);

    public InstallationsViewModelTests()
    {
        _ws = Workspace.Open(_root);
        var r = new DeviceRegistry();
        r.AddOrUpdate(A);
        r.AddOrUpdate(B);
        _ws.SaveRegistry(r);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private InstallationsViewModel Vm(Action? openScan = null) => new(_ws, _settings, openScan);

    /// <summary>An installation with both devices, scanned in 3D: every LED placed, one of them uncertain.</summary>
    private void SaveScanned(string id, string name = "Tree")
    {
        var inst = Installation.CreateUnscanned([A, B]);
        inst.Name = name;
        for (int i = 0; i < inst.Leds.Count; i++)
        {
            var led = inst.Leds[i];
            led.Position = new Vector3(i, 1, 0);
            led.Status = i == 0 ? LedStatus.Uncertain : LedStatus.Measured;
            led.Confidence = i == 0 ? 0.4f : 0.8f;
            led.Observations = 3;
        }

        inst.Calibration = new ScanCalibration(1000, 0, 640, 480, 4);
        inst.DeviceGroups["both"] = ["aa", "bb"];
        inst.DeviceGroups["right"] = ["bb"];
        _ws.SaveInstallation(id, inst);
    }

    private static void Toggle(InstallationItemViewModel item, string deviceId, bool on) =>
        item.Devices.Single(c => c.Device.Id == deviceId).IsOn = on;

    [Fact]
    public void Create_adds_a_saved_unscanned_installation_and_selects_it()
    {
        var vm = Vm();
        vm.CreateCommand.Execute(null);

        var item = Assert.Single(vm.Items);
        Assert.Same(item, vm.Selected);
        Assert.Equal(ScanState.Unscanned, item.ScanState);
        Assert.Equal([item.Id], _ws.InstallationIds());
        Assert.Equal(["Left", "Right"], item.Devices.Select(c => c.Device.Name));
        Assert.All(item.Devices, c => Assert.False(c.IsOn));
    }

    [Fact]
    public void Rename_is_saved_and_an_empty_name_is_ignored()
    {
        SaveScanned("tree");
        var item = Vm().Items.Single();

        item.Name = "  Window wall ";
        item.Name = "  ";

        Assert.Equal("Window wall", item.Name);
        Assert.Equal("Window wall", _ws.LoadInstallation("tree").Name);
    }

    [Fact]
    public void Duplicate_copies_leds_and_groups_under_a_new_id()
    {
        SaveScanned("tree");
        var vm = Vm();
        vm.Selected = vm.Items.Single();

        vm.DuplicateCommand.Execute(null);

        Assert.Equal(2, vm.Items.Count);
        var copy = vm.Selected!;
        Assert.NotEqual("tree", copy.Id);
        Assert.Equal("Tree copy", copy.Name);

        var saved = _ws.LoadInstallation(copy.Id);
        var original = _ws.LoadInstallation("tree");
        Assert.Equal("Tree", original.Name);
        Assert.Equal(original.Leds.Select(l => (l.Ref, l.Position, l.Status, l.Confidence, l.Observations)),
            saved.Leds.Select(l => (l.Ref, l.Position, l.Status, l.Confidence, l.Observations)));
        Assert.Equal(original.Calibration, saved.Calibration);
        Assert.Equal(["aa", "bb"], saved.DeviceGroups["both"]);
        Assert.Equal(["bb"], saved.DeviceGroups["right"]);

        // The copy is independent: changing it leaves the original alone.
        Toggle(copy, "bb", false);
        Assert.Equal(5, _ws.LoadInstallation("tree").Leds.Count);
        Assert.Equal(["aa", "bb"], _ws.LoadInstallation("tree").DeviceGroups["both"]);
    }

    [Fact]
    public void Delete_removes_the_file_and_forgets_it_as_last_opened()
    {
        SaveScanned("tree");
        _settings.LastInstallationId = "tree";
        var vm = Vm();
        vm.Selected = vm.Items.Single();

        vm.DeleteCommand.Execute(null);

        Assert.Empty(vm.Items);
        Assert.Null(vm.Selected);
        Assert.Empty(_ws.InstallationIds());
        Assert.Null(_settings.LastInstallationId);
    }

    [Fact]
    public void Scan_state_reports_scanned_with_the_uncertain_count()
    {
        SaveScanned("tree");
        var item = Vm().Items.Single();
        Assert.Equal(ScanState.Scanned, item.ScanState);
        Assert.Equal("Scanned, 1 uncertain", item.ScanStateText);
    }

    [Fact]
    public void Removing_a_device_marks_needs_rescan_and_keeps_the_other_positions()
    {
        SaveScanned("tree");
        var item = Vm().Items.Single();
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Toggle(item, "bb", false);

        Assert.Equal(ScanState.NeedsRescan, item.ScanState);
        Assert.Contains(nameof(InstallationItemViewModel.ScanStateText), raised);
        var saved = _ws.LoadInstallation("tree");
        Assert.Equal(["aa"], saved.Devices.Select(d => d.Id));
        Assert.Equal(3, saved.Leds.Count);
        Assert.All(saved.Leds, l => Assert.Equal("aa", l.Ref.DeviceId));
        Assert.Equal(new Vector3(1, 1, 0), saved.Leds[1].Position);
        Assert.Null(saved.Calibration);
        Assert.True(saved.NeedsRescan);
        Assert.Equal(ScanState.NeedsRescan, Vm().Items.Single().ScanState); // survives a reload
    }

    [Fact]
    public void Adding_a_device_to_a_scanned_installation_marks_needs_rescan()
    {
        var inst = Installation.CreateUnscanned([A]);
        inst.Mode = ScanMode.Wall2D; // no calibration in wall mode
        foreach (var led in inst.Leds) { led.Status = LedStatus.Measured; led.Confidence = 0.8f; }
        _ws.SaveInstallation("wall", inst);
        var item = Vm().Items.Single();
        Assert.Equal(ScanState.Scanned, item.ScanState);

        Toggle(item, "bb", true);

        Assert.Equal(ScanState.NeedsRescan, item.ScanState);
        // Chain order follows the registry order, new LEDs are unscanned.
        Assert.Equal(new LedRef[] { new("aa", 0), new("aa", 1), new("aa", 2), new("bb", 0), new("bb", 1) }, _ws.LoadInstallation("wall").Leds.Select(l => l.Ref));
    }

    [Fact]
    public void Groups_referencing_a_removed_device_are_cleaned()
    {
        SaveScanned("tree");
        var item = Vm().Items.Single();

        Toggle(item, "bb", false);

        var saved = _ws.LoadInstallation("tree");
        Assert.Equal(["aa"], saved.DeviceGroups["both"]);
        Assert.Empty(saved.DeviceGroups["right"]); // the named group stays, empty
        Assert.All(item.Groups, g => Assert.Equal(["aa"], g.Members.Select(m => m.Device.Id)));
    }

    [Fact]
    public void Groups_can_be_added_renamed_filled_and_removed()
    {
        SaveScanned("tree");
        var item = Vm().Items.Single();

        item.AddGroupCommand.Execute(null);
        var g = item.Groups.Single(x => x.Name == "Group 1");
        Assert.Equal("Group 1", g.Name);
        g.Name = "left side";
        g.Name = "both"; // taken: ignored
        g.Name = " ";    // empty: ignored
        g.Members.Single(m => m.Device.Id == "aa").IsOn = true;

        Assert.Equal("left side", g.Name);
        Assert.Equal(["aa"], _ws.LoadInstallation("tree").DeviceGroups["left side"]);
        Assert.False(_ws.LoadInstallation("tree").DeviceGroups.ContainsKey("Group 1"));

        item.RemoveGroupCommand.Execute(g);
        Assert.Equal(["both", "right"], _ws.LoadInstallation("tree").DeviceGroups.Keys.Order());
        Assert.Equal(2, item.Groups.Count);
    }

    [Fact]
    public void A_device_no_longer_in_the_registry_is_still_listed_so_it_can_be_removed()
    {
        SaveScanned("tree");
        _ws.SaveRegistry(new DeviceRegistry { Devices = { A } });

        var item = Vm().Items.Single();

        Assert.Equal(["aa", "bb"], item.Devices.Select(c => c.Device.Id));
        Assert.True(item.Devices[1].IsOn);
    }

    [Fact]
    public void A_registry_rename_or_new_address_is_taken_over_without_a_rescan()
    {
        SaveScanned("tree");
        _ws.SaveRegistry(new DeviceRegistry { Devices = { A with { Name = "Tree top", Address = "10.0.0.9" }, B } });

        var item = Vm().Items.Single();

        Assert.Equal(ScanState.Scanned, item.ScanState);
        Assert.Equal("10.0.0.9", _ws.LoadInstallation("tree").Devices[0].Address);
        Assert.Equal("Tree top", item.Devices[0].Device.Name);
    }

    [Fact]
    public void Open_scan_remembers_the_installation_and_asks_for_the_scan_screen()
    {
        SaveScanned("tree");
        int opened = 0;
        var vm = Vm(() => opened++);
        vm.Selected = vm.Items.Single();

        vm.OpenScanCommand.Execute(null);

        Assert.Equal("tree", _settings.LastInstallationId);
        Assert.Equal(1, opened);
    }

    [Fact]
    public void A_damaged_file_is_reported_and_the_others_still_load()
    {
        SaveScanned("tree");
        File.WriteAllText(Path.Combine(_ws.InstallationsFolder, "broken.json"), "{ nope");

        var vm = Vm();

        Assert.Equal("tree", Assert.Single(vm.Items).Id);
        Assert.Contains("broken", vm.Notice);
    }

    [Fact]
    public void Refresh_picks_up_new_registry_devices_and_keeps_the_selection()
    {
        SaveScanned("tree");
        var vm = Vm();
        vm.Selected = vm.Items.Single();
        var r = _ws.LoadRegistry();
        r.AddOrUpdate(new DeviceInfo("cc", "twinkly", "10.0.0.3", "Star", 1, ColorFormat.Rgb));
        _ws.SaveRegistry(r);

        vm.Refresh();

        Assert.Equal("tree", vm.Selected?.Id);
        Assert.Equal(3, vm.Selected!.Devices.Count);
    }

    [Fact]
    public void Removing_a_device_in_wall_mode_also_marks_needs_rescan()
    {
        var inst = Installation.CreateUnscanned([A, B]);
        inst.Mode = ScanMode.Wall2D;
        foreach (var led in inst.Leds) { led.Status = LedStatus.Measured; led.Confidence = 0.8f; }
        _ws.SaveInstallation("wall", inst);
        var item = Vm().Items.Single();
        Assert.Equal(ScanState.Scanned, item.ScanState);

        Toggle(item, "bb", false);

        Assert.Equal(ScanState.NeedsRescan, item.ScanState);
        Assert.True(_ws.LoadInstallation("wall").NeedsRescan);
    }

    [Fact]
    public void Opening_the_screen_writes_nothing_and_keeps_the_installations_device_order()
    {
        SaveScanned("tree");
        _ws.SaveRegistry(new DeviceRegistry { Devices = { B, A } }); // other order than the installation
        string path = Path.Combine(_ws.InstallationsFolder, "tree.json");
        byte[] before = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);

        var vm = Vm();
        vm.Refresh();

        Assert.Equal(["aa", "bb"], vm.Items.Single().Devices.Select(c => c.Device.Id));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Equal([path], Directory.GetFiles(_ws.InstallationsFolder));
    }

    [Fact]
    public void A_newly_ticked_device_goes_to_the_end_of_the_chain()
    {
        _ws.SaveInstallation("one", Installation.CreateUnscanned([B]));
        var item = Vm().Items.Single();

        Toggle(item, "aa", true); // first in the registry

        Assert.Equal(["bb", "aa"], _ws.LoadInstallation("one").Devices.Select(d => d.Id));
    }

    [Fact]
    public void Renaming_a_group_keeps_the_groups_sorted()
    {
        SaveScanned("tree");
        var item = Vm().Items.Single();
        var both = item.Groups[0];

        both.Name = "zeta";

        Assert.Equal(["right", "zeta"], item.Groups.Select(g => g.Name));
        Assert.Same(both, item.Groups[1]);
    }

    /// <summary>Makes every write to the installations folder fail: a file stands where the folder was.</summary>
    private void BreakFolder()
    {
        Directory.Delete(_ws.InstallationsFolder, true);
        File.WriteAllText(_ws.InstallationsFolder, "");
    }

    private void RepairFolder()
    {
        File.Delete(_ws.InstallationsFolder);
        Directory.CreateDirectory(_ws.InstallationsFolder);
    }

    [Fact]
    public void A_failed_save_is_reported_marked_unsaved_and_the_next_change_saves_everything()
    {
        SaveScanned("tree");
        var vm = Vm();
        var item = vm.Items.Single();
        BreakFolder();

        item.Name = "Renamed";
        Toggle(item, "bb", false);
        item.AddGroupCommand.Execute(null);
        item.Groups[0].Name = "all";
        item.Groups[0].Members[0].IsOn = false;
        item.RemoveGroupCommand.Execute(item.Groups[0]);

        Assert.True(item.Unsaved);
        Assert.Contains("could not be saved", vm.Notice);
        Assert.Equal("Renamed", item.Name);

        RepairFolder();
        item.Name = "Renamed again";

        Assert.False(item.Unsaved);
        Assert.Null(vm.Notice);
        var saved = _ws.LoadInstallation("tree");
        Assert.Equal("Renamed again", saved.Name);
        Assert.Equal(["aa"], saved.Devices.Select(d => d.Id));
    }

    [Fact]
    public void Refresh_drops_changes_that_could_not_be_saved()
    {
        SaveScanned("tree");
        var vm = Vm();
        string path = Path.Combine(_ws.InstallationsFolder, "tree.json");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) // replacing an open file fails on Windows
            vm.Items.Single().Name = "Renamed";
        if (!vm.Items.Single().Unsaved) return; // a system that lets an open file be replaced

        vm.Refresh();

        Assert.Equal("Tree", vm.Items.Single().Name);
        Assert.False(vm.Items.Single().Unsaved);
        Assert.Null(vm.Notice);
    }

    [Fact]
    public void Failed_create_and_duplicate_are_reported_and_add_nothing()
    {
        SaveScanned("tree");
        var vm = Vm();
        vm.Selected = vm.Items.Single();
        BreakFolder();

        vm.CreateCommand.Execute(null);
        Assert.Contains("could not be saved", vm.Notice);
        vm.DuplicateCommand.Execute(null);

        Assert.Contains("copy could not be saved", vm.Notice);
        Assert.Single(vm.Items);
        Assert.Equal("Tree", vm.Selected!.Name); // the name borrowed for the copy is put back
    }

    [Fact]
    public void A_failed_delete_is_reported_and_keeps_the_installation()
    {
        SaveScanned("tree");
        _settings.LastInstallationId = "tree";
        var vm = Vm();
        vm.Selected = vm.Items.Single();
        BreakFolder(); // on Windows deleting below a file is an error; elsewhere it may count as already gone

        vm.DeleteCommand.Execute(null);

        if (vm.Notice == null) return;
        Assert.Contains("could not be deleted", vm.Notice);
        Assert.Single(vm.Items);
        Assert.Equal("tree", _settings.LastInstallationId);
    }

    [Fact]
    public void A_settings_save_error_does_not_escape_delete_or_open_scan()
    {
        SaveScanned("tree");
        _settings.PropertyChanged += (_, _) => throw new IOException("disk full");
        int opened = 0;
        var vm = Vm(() => opened++);
        vm.Selected = vm.Items.Single();

        vm.OpenScanCommand.Execute(null);
        Assert.Equal(1, opened);
        Assert.Contains("disk full", vm.Notice);

        vm.DeleteCommand.Execute(null);
        Assert.Empty(vm.Items);
        Assert.Contains("disk full", vm.Notice);
    }

    [Theory]
    [InlineData("{ nope")]
    [InlineData("{\"Version\": 999}")]
    public void A_damaged_device_list_is_reported_and_installations_keep_their_devices(string content)
    {
        SaveScanned("tree");
        File.WriteAllText(_ws.DevicesPath, content);
        byte[] before = File.ReadAllBytes(Path.Combine(_ws.InstallationsFolder, "tree.json"));

        var vm = Vm();
        vm.Refresh();

        Assert.Contains("device list could not be read", vm.Notice);
        var item = vm.Items.Single();
        Assert.Equal(["aa", "bb"], item.Devices.Where(c => c.IsOn).Select(c => c.Device.Id));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_ws.InstallationsFolder, "tree.json")));
    }

    [Fact]
    public void An_unreadable_installations_folder_is_reported_not_thrown()
    {
        var vm = Vm();
        BreakFolder();

        vm.Refresh();

        Assert.Empty(vm.Items);
        Assert.Contains("could not be read", vm.Notice);
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Shell_shows_the_installations_screen_and_open_scan_navigates_to_scan()
    {
        SaveScanned("tree");
        var shell = TestShell.Create(_ws, _settings);
        shell.NavigateCommand.Execute("Installations");
        var vm = Assert.IsType<InstallationsViewModel>(shell.CurrentPage);
        vm.Selected = vm.Items.Single();

        vm.OpenScanCommand.Execute(null);

        Assert.Equal("Scan", shell.CurrentPage.Title);
    }

    [AvaloniaFact]
    public void The_screen_renders_the_list_and_the_selected_installation()
    {
        SaveScanned("tree");
        var shell = TestShell.Create(_ws, _settings);
        shell.NavigateCommand.Execute("Installations");
        var vm = (InstallationsViewModel)shell.CurrentPage;
        vm.Selected = vm.Items.Single();
        var window = new Window { Width = 1200, Height = 700, Content = new MainView { DataContext = shell } };
        window.Show();

        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("Scanned, 1 uncertain", texts);
        Assert.Equal(2 + 2 + 2, window.GetVisualDescendants().OfType<CheckBox>().Count()); // devices + members of "both" and "right"
    }
}
