using System.Text.Json;
using System.Text.Json.Serialization;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App;

/// <summary>The folder everything the app saves lives in: <c>devices.json</c>, <c>installations/&lt;id&gt;.json</c> (and <c>&lt;id&gt;.stops.json</c>, the camera stops of its scan),
/// <c>shows/&lt;name&gt;.show.json</c>, <c>music/</c> (analysis caches), <c>backup/</c> (movie backup root) and
/// <c>settings.json</c>. Files are read and written by the library stores (atomic, versioned).</summary>
public sealed class Workspace
{
    private const string ShowSuffix = ".show.json";
    private static readonly JsonSerializerOptions SettingsJson = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private static readonly JsonSerializerOptions StopsJson = new()
    {
        IncludeFields = true, // Vector2
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, // a drift that could not be measured is NaN
    };

    private Workspace(string root) => Root = root;

    /// <summary>The <c>LIGHTSHOW_WORKSPACE</c> environment variable if set, else <c>LightShow</c> in the user's documents
    /// (on Android: the app's own files folder).</summary>
    // ponytail: the folder is chosen by environment variable only; add a pointer file outside the workspace when a
    // "change workspace folder" button is wanted.
    public static string DefaultRoot =>
        Environment.GetEnvironmentVariable("LIGHTSHOW_WORKSPACE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LightShow");

    /// <summary>Opens the workspace at <paramref name="root"/>, creating the folder and its sub-folders if missing.</summary>
    public static Workspace Open(string root)
    {
        var ws = new Workspace(Path.GetFullPath(root));
        foreach (string dir in new[] { ws.InstallationsFolder, ws.ShowsFolder, ws.MusicFolder, ws.BackupFolder })
            Directory.CreateDirectory(dir);
        return ws;
    }

    public string Root { get; }
    public string DevicesPath => Path.Combine(Root, "devices.json");
    public string SettingsPath => Path.Combine(Root, "settings.json");
    public string InstallationsFolder => Path.Combine(Root, "installations");
    public string ShowsFolder => Path.Combine(Root, "shows");
    /// <summary>Music analysis caches.</summary>
    public string MusicFolder => Path.Combine(Root, "music");
    /// <summary>Root for <see cref="MovieBackup"/>.</summary>
    public string BackupFolder => Path.Combine(Root, "backup");

    /// <summary>The saved registry, or an empty one if none was saved yet.</summary>
    public DeviceRegistry LoadRegistry() => File.Exists(DevicesPath) ? DeviceRegistryStore.Load(DevicesPath) : new DeviceRegistry();
    public void SaveRegistry(DeviceRegistry registry) => DeviceRegistryStore.Save(registry, DevicesPath);

    /// <summary>Ids of the saved installations, sorted.</summary>
    public IReadOnlyList<string> InstallationIds() => [.. Names(InstallationsFolder, ".json").Where(n => !n.EndsWith(".stops", StringComparison.OrdinalIgnoreCase) && !n.EndsWith(".stops.draft", StringComparison.OrdinalIgnoreCase))];
    public Installation LoadInstallation(string id) => InstallationStore.Load(InstallationPath(id));
    public void SaveInstallation(string id, Installation installation) => InstallationStore.Save(installation, InstallationPath(id));
    public void DeleteInstallation(string id)
    {
        File.Delete(InstallationPath(id));
        File.Delete(StopsPath(id));
        File.Delete(StopsPath(id, draft: true));
    }

    /// <summary>The camera stops the installation was scanned from, or null if none were saved or the file cannot be
    /// read (they only help a later scan; without them it starts again).</summary>
    /// <param name="draft">The stops captured since the last save (<c>&lt;id&gt;.stops.draft.json</c>) instead.</param>
    public Pages.SavedStops? LoadStops(string id, bool draft = false)
    {
        string path = StopsPath(id, draft);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Pages.SavedStops>(File.ReadAllText(path), StopsJson) : null; }
        catch (Exception e) when (e is JsonException or NotSupportedException or IOException or UnauthorizedAccessException) { return null; }
    }

    public void SaveStops(string id, Pages.SavedStops stops, bool draft = false) =>
        AtomicFile.WriteAllText(StopsPath(id, draft), JsonSerializer.Serialize(stops, StopsJson));
    public void DeleteStopsDraft(string id) => File.Delete(StopsPath(id, draft: true));

    /// <summary>Names of the saved shows, sorted.</summary>
    public IReadOnlyList<string> ShowNames() => Names(ShowsFolder, ShowSuffix);
    public Show LoadShow(string name) => ShowStore.Load(ShowPath(name));
    public void SaveShow(string name, Show show) => ShowStore.Save(show, ShowPath(name));
    public void DeleteShow(string name) => File.Delete(ShowPath(name));

    /// <summary>The saved settings, or defaults if none were saved yet.</summary>
    /// <exception cref="InvalidDataException">The file is damaged or was saved by a newer release.</exception>
    public AppSettings LoadSettings()
    {
        if (!File.Exists(SettingsPath)) return new AppSettings();
        AppSettings? s;
        try { s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), SettingsJson); }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new InvalidDataException($"'{SettingsPath}' is not a settings file: {e.Message}", e);
        }

        if (s == null) throw new InvalidDataException($"'{SettingsPath}' does not contain settings.");
        if (s.Version > AppSettings.CurrentVersion)
            throw new InvalidDataException(
                $"'{SettingsPath}' is settings version {s.Version}; this program reads up to version {AppSettings.CurrentVersion}. Update the program to open it.");
        s.AudioLatencyMs ??= new(); // an explicit JSON null
        return s;
    }

    public void SaveSettings(AppSettings settings) => AtomicFile.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, SettingsJson));

    private string InstallationPath(string id) => Path.Combine(InstallationsFolder, FileName(id) + ".json");
    private string StopsPath(string id, bool draft = false) => Path.Combine(InstallationsFolder, FileName(id) + (draft ? ".stops.draft.json" : ".stops.json"));
    private string ShowPath(string name) => Path.Combine(ShowsFolder, FileName(name) + ShowSuffix);

    private static IReadOnlyList<string> Names(string folder, string suffix) =>
        [.. Directory.EnumerateFiles(folder, "*" + suffix).Select(f => Path.GetFileName(f)[..^suffix.Length]).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Ids and names become file names, so one that is not a plain file name (empty, "..", with a path
    /// separator or another character files cannot have) is refused instead of writing outside its folder.</summary>
    private static string FileName(string name) =>
        name.Length == 0 || name.Trim('.', ' ').Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['/', '\\']) >= 0
            ? throw new ArgumentException($"'{name}' cannot be used as a file name.", nameof(name))
            : name;
}
