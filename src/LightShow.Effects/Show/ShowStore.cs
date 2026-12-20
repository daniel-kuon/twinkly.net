using System.Text.Json;

namespace LightShow.Effects;

/// <summary>Persists a <see cref="Show"/> as JSON.</summary>
public static class ShowStore
{
    /// <summary>JSON settings that know every built-in effect.</summary>
    internal static JsonSerializerOptions Options
    {
        get
        {
            EffectRegistry.EnsureRegistered();
            return EffectJson.Options;
        }
    }

    public static void Save(Show s, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(s, new JsonSerializerOptions(Options) { WriteIndented = true }));

    public static Show Load(string path) =>
        JsonSerializer.Deserialize<Show>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"'{path}' does not contain a show.");
}
