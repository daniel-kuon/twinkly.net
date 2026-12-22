namespace LightShow.App;

/// <summary>Owns the shared <see cref="AppSettings"/>: reads them at the start and saves every change at once.
/// Trouble with the file never throws; it is reported through <see cref="StartupInfo.Notice"/>.</summary>
public sealed class SettingsService
{
    private readonly Workspace _workspace;
    private readonly StartupInfo _startup;

    public SettingsService(Workspace workspace, StartupInfo startup)
    {
        _workspace = workspace;
        _startup = startup;
        try
        {
            Settings = workspace.LoadSettings();
        }
        catch (InvalidDataException e) when (LightShow.Core.FileVersion.IsNewer(e))
        {
            // Not damaged: the newer release finds its file as it left it (the workspace saves nothing over it).
            Settings = new AppSettings();
            startup.Notice = "settings.json is from a newer LightShow: using defaults, and changes are not saved.";
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Settings = new AppSettings();
            startup.Notice = $"Settings could not be read, using defaults. {e.Message}";
            // The next save replaces settings.json, so a damaged file is moved aside instead of being lost.
            if (e is InvalidDataException)
                try
                {
                    File.Move(workspace.SettingsPath, workspace.SettingsPath + ".bad", overwrite: true);
                    startup.Notice += " The unreadable file was kept as settings.json.bad.";
                }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* then it is overwritten */ }
        }

        Settings.PropertyChanged += (_, _) => Save();
    }

    public AppSettings Settings { get; }

    /// <summary>Property changes save by themselves; call this after changing <see cref="AppSettings.AudioLatencyMs"/>.
    /// Nothing is written over a settings file of a newer release (<see cref="Workspace.SettingsAreNewer"/>).</summary>
    public void Save()
    {
        try { _workspace.SaveSettings(Settings); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _startup.Notice = $"Settings could not be saved. {e.Message}"; }
    }
}
