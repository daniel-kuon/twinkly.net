using System.Text.Json;
using System.Text.Json.Serialization;

namespace LightShow.Core;

/// <summary>Persists a <see cref="DeviceRegistry"/> as JSON (<c>devices.json</c>).</summary>
public static class DeviceRegistryStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Saved through <see cref="AtomicFile"/>, so a crash mid-save cannot leave a half-written file.</summary>
    public static void Save(DeviceRegistry r, string path) => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(r, Options));

    /// <exception cref="InvalidDataException">The file is not a device registry this version can read: damaged, something
    /// else, or saved by a newer release (then <see cref="FileVersion.IsNewer"/> says so: that file is to be kept as it
    /// is). (A missing or locked file still throws the usual <see cref="IOException"/>.)</exception>
    public static DeviceRegistry Load(string path)
    {
        string json = File.ReadAllText(path);
        FileVersion.ThrowIfNewer(json, DeviceRegistry.CurrentVersion, path, "device registry");
        DeviceRegistry? r;
        try { r = JsonSerializer.Deserialize<DeviceRegistry>(json, Options); }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new InvalidDataException($"'{path}' is not a device registry file: {e.Message}", e);
        }

        if (r == null) throw new InvalidDataException($"'{path}' does not contain a device registry.");
        if (r.Version > DeviceRegistry.CurrentVersion)
            throw new InvalidDataException(
                $"'{path}' is device registry version {r.Version}; this program reads up to version {DeviceRegistry.CurrentVersion}. Update the program to open it.");
        return r;
    }
}
