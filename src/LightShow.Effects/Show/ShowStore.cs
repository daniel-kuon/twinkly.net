using System.Text.Json;
using LightShow.Core;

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

    /// <summary>Saved through <see cref="AtomicFile"/>, so a crash mid-save cannot leave a half-written show.</summary>
    public static void Save(Show s, string path) => AtomicFile.WriteAllText(path, ToJson(s));

    /// <summary>The show as the text <see cref="Save"/> writes, e.g. to take a copy now and write it later.</summary>
    public static string ToJson(Show s) => JsonSerializer.Serialize(s, new JsonSerializerOptions(Options) { WriteIndented = true });

    /// <exception cref="InvalidDataException">The file is not a show this version can read: damaged, something else, using
    /// an effect this release does not have, or saved by a newer release. (A missing or locked file still throws the usual
    /// <see cref="IOException"/>.)</exception>
    public static Show Load(string path)
    {
        Show? s;
        try { s = JsonSerializer.Deserialize<Show>(File.ReadAllText(path), Options); }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new InvalidDataException($"'{path}' is not a show file: {e.Message}", e);
        }

        if (s == null) throw new InvalidDataException($"'{path}' does not contain a show.");
        if (s.Version > Show.CurrentVersion)
            throw new InvalidDataException(
                $"'{path}' is show version {s.Version}; this program reads up to version {Show.CurrentVersion}. Update the program to open it.");
        return s;
    }
}
