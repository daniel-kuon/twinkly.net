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
        Normalise(s);
        return s;
    }

    /// <summary>Makes a show read from a file safe to use, whoever wrote the file: lists that are null become empty, entries
    /// that are null are dropped, as are layers and clips without an effect and parameter values that are null; a designed
    /// effect keeps its first <see cref="DesignedEffect.MaxParams"/> parameters.</summary>
    private static void Normalise(Show s)
    {
        s.Palettes = [.. Clean(s.Palettes).Where(p => p.Name != null && p.Stops != null)];
        s.Groups = Clean(s.Groups);
        s.Scenes = Clean(s.Scenes);
        s.Timelines = Clean(s.Timelines);
        s.Designs = Clean(s.Designs);
        foreach (var group in s.Groups)
        {
            (group.Id, group.Name) = (group.Id ?? "", group.Name ?? "");
            group.Content ??= new Timeline();
            group.Exposed = Clean(group.Exposed);
        }
        foreach (var scene in s.Scenes)
        {
            scene.Name ??= "";
            scene.Layers = Layers(scene.Layers);
        }
        foreach (var timeline in s.Timelines.Concat(s.Groups.Select(g => g.Content)))
        {
            timeline.Name ??= "";
            timeline.Tracks = Clean(timeline.Tracks);
            foreach (var track in timeline.Tracks)
            {
                track.Name ??= "";
                track.Clips = [.. Clean(track.Clips).Where(c => c.Content != null)];
            }
        }
        foreach (var design in s.Designs)
        {
            (design.Id, design.Name, design.Description) = (design.Id ?? "", design.Name ?? "", design.Description ?? "");
            design.Layers = Layers(design.Layers);
            design.Params = [.. Clean(design.Params).Take(DesignedEffect.MaxParams)];
            foreach (var p in design.Params)
                (p.Name, p.Label, p.Description, p.Unit, p.Palette) = (p.Name ?? "", p.Label ?? "", p.Description ?? "", p.Unit ?? "", p.Palette ?? "Rainbow");
        }
        foreach (var effect in s.AllEffects())
        {
            if (effect is PaletteEffect palette) palette.PaletteName ??= "";
            foreach (string name in effect.Params.Where(p => p.Value == null).Select(p => p.Key).ToList())
                effect.Params.Remove(name);
        }

        static List<T> Clean<T>(List<T>? list) where T : class => [.. (list ?? []).Where(x => x != null)];
        static List<Layer> Layers(List<Layer>? list) => [.. Clean(list).Where(l => l.Content != null)];
    }
}
