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

    public static void Save(Installation i, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(i, Options));

    public static Installation Load(string path) =>
        JsonSerializer.Deserialize<Installation>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"'{path}' does not contain an installation.");
}
