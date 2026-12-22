using System.Text.Json;
using System.Text.Json.Serialization;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App;

/// <summary>The folder everything the app saves lives in: <c>devices.json</c>, <c>installations/&lt;id&gt;.json</c> (and <c>&lt;id&gt;.stops.json</c>, the camera stops of its scan),
/// <c>shows/&lt;name&gt;.show.json</c>, <c>presets.json</c> (effect presets), <c>music/</c> (analysis caches), <c>backup/</c> (movie backup root) and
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
    public string PresetsPath => Path.Combine(Root, "presets.json");
    /// <summary>The effect presets, shared by every screen of this workspace. Read on first use.</summary>
    public PresetLibrary Presets => field ??= new PresetLibrary(PresetsPath);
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
    public Pages.SavedStops? LoadStops(string id, bool draft = false) => ReadStops(StopsPath(id, draft));

    /// <summary>The stops in this file, or null if it is not there or cannot be read.</summary>
    public static Pages.SavedStops? ReadStops(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Pages.SavedStops>(File.ReadAllText(path), StopsJson) : null; }
        catch (Exception e) when (e is JsonException or NotSupportedException or IOException or UnauthorizedAccessException) { return null; }
    }

    public void SaveStops(string id, Pages.SavedStops stops, bool draft = false) =>
        AtomicFile.WriteAllText(StopsPath(id, draft), JsonSerializer.Serialize(stops, StopsJson));
    public void DeleteStopsDraft(string id) => File.Delete(StopsPath(id, draft: true));

    /// <summary>Names of the saved shows, sorted.</summary>
    public IReadOnlyList<string> ShowNames() => [.. Names(ShowsFolder, ShowSuffix).Where(n => !n.StartsWith('.'))]; // not the autosave
    public Show LoadShow(string name) => ShowStore.Load(ShowPath(name));
    public void SaveShow(string name, Show show) => ShowStore.Save(show, ShowPath(name));
    public void DeleteShow(string name) => File.Delete(ShowPath(name));

    // The open show as of its last change (shows/.autosave.show.json) and, beside it, the name it had.
    private string AutosavePath => Path.Combine(ShowsFolder, ".autosave" + ShowSuffix);
    private string AutosaveNamePath => Path.Combine(ShowsFolder, ".autosave.name");

    /// <param name="showJson">The show as <see cref="ShowStore.ToJson"/> gives it.</param>
    public void SaveAutosave(string name, string showJson)
    {
        AtomicFile.WriteAllText(AutosavePath, showJson);
        AtomicFile.WriteAllText(AutosaveNamePath, name);
    }

    /// <summary>The name of the show an autosave is there for, or null.</summary>
    public string? AutosaveName()
    {
        try { return File.Exists(AutosavePath) ? File.Exists(AutosaveNamePath) ? File.ReadAllText(AutosaveNamePath) : "Show 1" : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <exception cref="InvalidDataException">The file is not a show this release can read.</exception>
    public Show LoadAutosave() => ShowStore.Load(AutosavePath);

    /// <summary>Never throws: a leftover autosave is only offered again.</summary>
    public void DeleteAutosave()
    {
        try
        {
            File.Delete(AutosavePath);
            File.Delete(AutosaveNamePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The saved settings, or defaults if none were saved yet.</summary>
    /// <exception cref="InvalidDataException">The file is damaged or was saved by a newer release (then
    /// <see cref="FileVersion.IsNewer"/> says so: that file is to be kept as it is).</exception>
    public AppSettings LoadSettings()
    {
        if (!File.Exists(SettingsPath)) return new AppSettings();
        string json = File.ReadAllText(SettingsPath);
        SettingsAreNewer = false;
        try { FileVersion.ThrowIfNewer(json, AppSettings.CurrentVersion, SettingsPath, "settings"); }
        catch (InvalidDataException)
        {
            SettingsAreNewer = true;
            throw;
        }
        AppSettings? s;
        try { s = JsonSerializer.Deserialize<AppSettings>(json, SettingsJson); }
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

    /// <summary><see cref="LoadSettings"/> found <c>settings.json</c> saved by a newer release: it is kept as it is,
    /// and <see cref="SaveSettings"/> writes nothing. Settings then hold until the app closes.</summary>
    public bool SettingsAreNewer { get; private set; }

    /// <summary>Does nothing while <see cref="SettingsAreNewer"/>: here, so that no screen that saves settings can
    /// write over the newer release's file.</summary>
    public void SaveSettings(AppSettings settings)
    {
        if (!SettingsAreNewer) AtomicFile.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, SettingsJson));
    }

    private string InstallationPath(string id) => Path.Combine(InstallationsFolder, FileName(id) + ".json");
    private string StopsPath(string id, bool draft = false) => Path.Combine(InstallationsFolder, FileName(id) + (draft ? ".stops.draft.json" : ".stops.json"));
    private string ShowPath(string name) => Path.Combine(ShowsFolder, FileName(name) + ShowSuffix);

    private static IReadOnlyList<string> Names(string folder, string suffix) =>
        [.. Directory.EnumerateFiles(folder, "*" + suffix).Select(f => Path.GetFileName(f)[..^suffix.Length]).Order(StringComparer.OrdinalIgnoreCase)];

    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a name can be a file name here and on every other platform a workspace may be carried to:
    /// not empty or "..", no path separator or other character files cannot have, no leading dot (the app's own
    /// files), and none of the device names Windows reserves (CON, NUL, COM1, …, also with an extension).</summary>
    public static bool IsFileName(string name) =>
        name.Trim('.', ' ').Length > 0 && !name.StartsWith('.') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.IndexOfAny(['/', '\\', ':']) < 0
        && !Reserved.Contains(name.Split('.')[0].Trim());

    /// <summary>Ids and names become file names, so one that is not a plain file name (<see cref="IsFileName"/>) is
    /// refused instead of writing outside its folder.</summary>
    private static string FileName(string name) =>
        IsFileName(name) ? name : throw new ArgumentException($"'{name}' cannot be used as a file name.", nameof(name));
}
