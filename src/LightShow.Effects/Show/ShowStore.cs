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

    /// <summary>Writes a temporary file next to <paramref name="path"/> and swaps it in, so a crash mid-save cannot leave a half-written show.</summary>
    public static void Save(Show s, string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(s, new JsonSerializerOptions(Options) { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static Show Load(string path) =>
        JsonSerializer.Deserialize<Show>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"'{path}' does not contain a show.");
}
