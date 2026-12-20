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
}
