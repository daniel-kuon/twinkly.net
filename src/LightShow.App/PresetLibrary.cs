using System.Text.Json;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App;

/// <summary>Effects saved under a name, for every show of the workspace (<c>presets.json</c>). Each one is listed as an
/// <see cref="EffectInfo"/> of the family <see cref="Family"/>, so it is picked, previewed, added and dragged like a
/// built-in effect; every <see cref="EffectInfo.Create"/> gives a fresh copy of the saved settings.</summary>
/// <remarks>Used from the UI thread only.</remarks>
public sealed class PresetLibrary
{
    public const string Family = "My presets";
    public const int MaxNameLength = 60;
    public const int CurrentVersion = 1;

    private sealed record Entry(string Name, Effect Effect);
    private sealed record PresetFile(int Version, List<Entry> Presets);

    private readonly string _path;
    private List<(string Name, string Json, EffectInfo Info)> _items = [];

    public PresetLibrary(string path)
    {
        _path = path;
        EffectRegistry.EnsureRegistered(); // the effect types are known to the reader from here on
        if (!File.Exists(path)) return;
        try
        {
            var file = JsonSerializer.Deserialize<PresetFile>(File.ReadAllText(path), EffectJson.Options)
                       ?? throw new InvalidDataException("the file is empty.");
            if (file.Version > CurrentVersion)
                throw new InvalidDataException($"it was saved by a newer release (version {file.Version}).");
            foreach (var e in file.Presets ?? [])
            {
                if (string.IsNullOrWhiteSpace(e?.Name) || e.Effect == null) throw new InvalidDataException("a preset has no name or no effect.");
                if (_items.Any(i => i.Name.Equals(e.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"the name '{e.Name.Trim()}' is used twice.");
                _items.Add(Item(e.Name.Trim(), e.Effect));
            }
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _items = [];
            LoadError = e.Message;
        }
    }

    /// <summary>Why <c>presets.json</c> could not be read, or null. While set, nothing is saved over the file.</summary>
    public string? LoadError { get; }

    /// <summary>The presets in the order they were first saved.</summary>
    public IReadOnlyList<EffectInfo> All => [.. _items.Select(i => i.Info)];

    /// <summary>After a preset was saved or deleted.</summary>
    public event Action? Changed;

    public static bool IsPreset(EffectInfo info) => info.Family == Family;

    /// <summary>Saves a copy of <paramref name="effect"/>'s settings as <paramref name="name"/>, replacing a preset of
    /// that name (case ignored). Its keys stretch with the clips made of it.</summary>
    /// <param name="seconds">How long the effect plays where it is saved from: what its keys' times are a share of.</param>
    /// <exception cref="ArgumentException">No name, a name too long, or a group copy or designed effect (those only point at something in their show).</exception>
    /// <exception cref="InvalidOperationException"><c>presets.json</c> could not be read when the app started.</exception>
    /// <exception cref="IOException">The file could not be written; nothing changed.</exception>
    public EffectInfo Save(string name, Effect effect, double seconds = 0)
    {
        name = name?.Trim() ?? "";
        if (name.Length == 0) throw new ArgumentException("Give the preset a name.");
        if (name.Length > MaxNameLength) throw new ArgumentException($"Keep the name under {MaxNameLength} characters.");
        if (effect is GroupInstanceEffect) throw new ArgumentException("A group copy only points at its show's group, so it cannot be a preset.");
        if (effect is DesignedEffectInstance) throw new ArgumentException("A designed effect lives in its show, so it cannot be a preset.");
        if (LoadError != null) throw new InvalidOperationException($"presets.json could not be read, so nothing is saved over it: {LoadError}");

        effect = Copy(JsonSerializer.Serialize(effect, EffectJson.Options));
        if (seconds > 0)
            foreach (var (param, keys) in effect.Params.Where(p => p.Value is KeyframeParam { Length: null }).ToList())
                effect.Params[param] = (KeyframeParam)keys with { Length = seconds };
        var item = Item(name, effect);
        var items = _items.ToList();
        int at = items.FindIndex(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) items[at] = item;
        else items.Add(item);
        Write(items);
        _items = items;
        Changed?.Invoke();
        return item.Info;
    }

    /// <returns>False if there is no preset of that name.</returns>
    /// <exception cref="IOException">The file could not be written; nothing changed.</exception>
    public bool Delete(string name)
    {
        var items = _items.Where(i => !i.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (items.Count == _items.Count) return false;
        Write(items);
        _items = items;
        Changed?.Invoke();
        return true;
    }

    private void Write(List<(string Name, string Json, EffectInfo Info)> items)
    {
        if (LoadError != null) throw new InvalidOperationException($"presets.json could not be read, so nothing is saved over it: {LoadError}");
        var file = new PresetFile(CurrentVersion, [.. items.Select(i => new Entry(i.Name, Copy(i.Json)))]);
        AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(file, new JsonSerializerOptions(EffectJson.Options) { WriteIndented = true }));
    }

    private static (string Name, string Json, EffectInfo Info) Item(string name, Effect effect)
    {
        string json = JsonSerializer.Serialize(effect, EffectJson.Options);
        string kind = EffectRegistry.All.FirstOrDefault(i => !IsPreset(i) && i.Create().GetType() == effect.GetType())?.DisplayName ?? "Effect";
        return (name, json, new EffectInfo("preset:" + name, name, Family, $"{kind} with saved settings.", () => Copy(json)));
    }

    private static Effect Copy(string json) => JsonSerializer.Deserialize<Effect>(json, EffectJson.Options)!;
}
