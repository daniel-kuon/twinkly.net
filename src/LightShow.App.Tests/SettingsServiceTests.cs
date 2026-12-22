using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-set-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public void Damaged_settings_fall_back_to_defaults_and_the_file_is_kept_aside()
    {
        var ws = Workspace.Open(_root);
        File.WriteAllText(ws.SettingsPath, "{ nope");
        var startup = new StartupInfo();

        var service = new SettingsService(ws, startup);
        service.Settings.DisplayUnit = CoordinateUnit.Percent; // saves over settings.json

        Assert.Contains("settings.json.bad", startup.Notice);
        Assert.Equal("{ nope", File.ReadAllText(ws.SettingsPath + ".bad"));
        Assert.Equal(CoordinateUnit.Percent, ws.LoadSettings().DisplayUnit);
    }

    [Fact]
    public void A_settings_file_from_a_newer_release_is_kept_and_not_overwritten()
    {
        var ws = Workspace.Open(_root);
        File.WriteAllText(ws.SettingsPath, "{\"Version\":2,\"DisplayUnit\":\"Feet\"}");
        byte[] before = File.ReadAllBytes(ws.SettingsPath);
        var startup = new StartupInfo();

        var service = new SettingsService(ws, startup);
        service.Settings.DisplayUnit = CoordinateUnit.Percent; // would save
        service.Save();

        Assert.Equal(before, File.ReadAllBytes(ws.SettingsPath));
        Assert.Equal("settings.json is from a newer LightShow: using defaults, and changes are not saved.", startup.Notice);
        Assert.Contains("newer", startup.Notice);
        Assert.False(File.Exists(ws.SettingsPath + ".bad"));
        Assert.Equal(CoordinateUnit.Percent, service.Settings.DisplayUnit); // it still holds until the app closes
    }
}
