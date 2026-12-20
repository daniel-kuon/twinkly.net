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

    /// <summary>Writes a temporary file next to <paramref name="path"/> and swaps it in, so a crash mid-save cannot leave a half-written file.</summary>
    public static void Save(Installation i, string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(i, Options));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static Installation Load(string path) =>
        JsonSerializer.Deserialize<Installation>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"'{path}' does not contain an installation.");
}
