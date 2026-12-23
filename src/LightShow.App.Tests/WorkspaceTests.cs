using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-ws-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public void Open_creates_the_folder_structure_and_loads_empty()
    {
        var ws = Workspace.Open(_root);

        Assert.True(Directory.Exists(Path.Combine(_root, "installations")));
        Assert.True(Directory.Exists(Path.Combine(_root, "shows")));
        Assert.True(Directory.Exists(Path.Combine(_root, "music")));
        Assert.True(Directory.Exists(Path.Combine(_root, "backup")));
        Assert.Empty(ws.LoadRegistry().Devices);
        Assert.Empty(ws.InstallationIds());
        Assert.Empty(ws.ShowNames());
        var s = ws.LoadSettings();
        Assert.Equal(CoordinateUnit.Meters, s.DisplayUnit);
        Assert.Null(s.LastInstallationId);
        Assert.Empty(s.AudioLatencyMs);
    }

    [Theory]
    [InlineData("CON"), InlineData("nul"), InlineData("COM1"), InlineData("LPT9.backup"), InlineData("Aux "), InlineData(".hidden"), InlineData(".."), InlineData(""), InlineData("a/b"), InlineData("a:b")]
    public void Names_that_cannot_be_file_names_on_every_platform_are_refused(string name)
    {
        var ws = Workspace.Open(_root);
        Assert.False(Workspace.IsFileName(name));
        Assert.Throws<ArgumentException>(() => ws.SaveShow(name, new Show()));
        Assert.Throws<ArgumentException>(() => ws.SaveInstallation(name, new Installation()));
        Assert.True(Workspace.IsFileName("Console"));
        Assert.True(Workspace.IsFileName("COM10"));
        Assert.True(Workspace.IsFileName("Xmas 2026 v1.2"));
    }

    [Fact]
    public void Registry_round_trips_through_devices_json()
    {
        var ws = Workspace.Open(_root);
        var r = new DeviceRegistry();
        r.AddOrUpdate(new DeviceInfo("aa:bb", "twinkly", "192.168.1.5", "Tree", 250, ColorFormat.Rgb));
        ws.SaveRegistry(r);

        Assert.True(File.Exists(Path.Combine(_root, "devices.json")));
        Assert.Equal(r.Devices, Workspace.Open(_root).LoadRegistry().Devices);
    }

    [Fact]
    public void Installation_round_trips_and_is_listed_and_deleted_by_id()
    {
        var ws = Workspace.Open(_root);
        var inst = Installation.CreateUnscanned([new DeviceInfo("aa:bb", "twinkly", "192.168.1.5", "Tree", 3, ColorFormat.Rgb)]);
        inst.Name = "Christmas tree";
        ws.SaveInstallation("tree", inst);

        Assert.True(File.Exists(Path.Combine(_root, "installations", "tree.json")));
        Assert.Equal(["tree"], ws.InstallationIds());
        var back = ws.LoadInstallation("tree");
        Assert.Equal("Christmas tree", back.Name);
        Assert.Equal(3, back.Leds.Count);

        ws.DeleteInstallation("tree");
        Assert.Empty(ws.InstallationIds());
    }

    [Fact]
    public void Show_round_trips_as_show_json()
    {
        var ws = Workspace.Open(_root);
        ws.SaveShow("party", new Show { Scenes = [new Scene { Name = "s1" }] });

        Assert.True(File.Exists(Path.Combine(_root, "shows", "party.show.json")));
        Assert.Equal(["party"], ws.ShowNames());
        Assert.Equal("s1", ws.LoadShow("party").Scenes.Single().Name);
    }

    [Fact]
    public void Settings_round_trip()
    {
        var ws = Workspace.Open(_root);
        var s = new AppSettings { DisplayUnit = CoordinateUnit.Percent, LastInstallationId = "tree" };
        s.AudioLatencyMs["Bluetooth speaker"] = 180.5;
        ws.SaveSettings(s);

        var back = Workspace.Open(_root).LoadSettings();
        Assert.Equal(CoordinateUnit.Percent, back.DisplayUnit);
        Assert.Equal("tree", back.LastInstallationId);
        Assert.Equal(180.5, back.AudioLatencyMs["Bluetooth speaker"]);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("{\"Version\": 999}")]
    public void Unreadable_or_newer_settings_are_reported_not_silently_replaced(string content)
    {
        var ws = Workspace.Open(_root);
        File.WriteAllText(ws.SettingsPath, content);
        Assert.Throws<InvalidDataException>(() => ws.LoadSettings());
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData("..")]
    public void Names_that_would_leave_the_workspace_are_rejected(string name)
    {
        var ws = Workspace.Open(_root);
        Assert.Throws<ArgumentException>(() => ws.SaveInstallation(name, new Installation()));
        Assert.Throws<ArgumentException>(() => ws.SaveShow(name, new Show()));
        Assert.Throws<ArgumentException>(() => ws.LoadShow(name));
    }
}
