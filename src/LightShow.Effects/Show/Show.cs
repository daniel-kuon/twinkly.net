using System.Text.Json;

namespace LightShow.Effects;

/// <summary>Everything the user has made: the document that <see cref="ShowStore"/> saves.</summary>
public sealed class Show
{
    /// <summary>File format version, for migrating shows saved by older releases. Files without it count as 1.</summary>
    public int Version { get; set; } = CurrentVersion;
    /// <summary>The newest file format this release reads and the one it writes.</summary>
    public const int CurrentVersion = 1;
    public List<Palette> Palettes { get; set; } = [];
    public List<GroupDefinition> Groups { get; set; } = [];
    public List<Scene> Scenes { get; set; } = [];
    public List<Timeline> Timelines { get; set; } = [];

    /// <summary>Gives <paramref name="copy"/> its own duplicate of the group it plays, so editing either group no longer affects the other.</summary>
    /// <returns><paramref name="copy"/>, now pointing at the new definition.</returns>
    public GroupInstanceEffect Detach(GroupInstanceEffect copy)
    {
        var source = Groups.Find(g => g.Id == copy.DefinitionId)
                     ?? throw new ArgumentException($"The show has no group '{copy.DefinitionId}'.", nameof(copy));
        var options = ShowStore.Options;
        var clone = JsonSerializer.Deserialize<GroupDefinition>(JsonSerializer.Serialize(source, options), options)!;
        clone.Id = Guid.NewGuid().ToString("N");
        clone.Name += " copy";
        Groups.Add(clone);
        copy.DefinitionId = clone.Id;
        return copy;
    }
}
