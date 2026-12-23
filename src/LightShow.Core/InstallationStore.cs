using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightShow.Core;

/// <summary>Persists an <see cref="Installation"/> as JSON.</summary>
public static class InstallationStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Saved through <see cref="AtomicFile"/>, so a crash mid-save cannot leave a half-written file.</summary>
    public static void Save(Installation i, string path) => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(i, Options));

    /// <exception cref="InvalidDataException">The file is not an installation this version can read: damaged, something
    /// else, or saved by a newer release. (A missing or locked file still throws the usual <see cref="IOException"/>.)</exception>
    public static Installation Load(string path)
    {
        Installation? i;
        try { i = JsonSerializer.Deserialize<Installation>(File.ReadAllText(path), Options); }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new InvalidDataException($"'{path}' is not an installation file: {e.Message}", e);
        }

        if (i == null) throw new InvalidDataException($"'{path}' does not contain an installation.");
        if (i.Version > Installation.CurrentVersion)
            throw new InvalidDataException(
                $"'{path}' is installation version {i.Version}; this program reads up to version {Installation.CurrentVersion}. Update the program to open it.");
        // An explicit JSON null: every reader of an installation walks these lists.
        if (i.Devices == null || i.Leds == null)
            throw new InvalidDataException($"'{path}' is not an installation file: its list of {(i.Devices == null ? "devices" : "LEDs")} is missing.");
        i.DeviceGroups ??= new();
        return i;
    }
}
