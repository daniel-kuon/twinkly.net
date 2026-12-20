using System.Text.Json;

namespace LightShow.Effects;

/// <summary>Everything the user has made: the document that <see cref="ShowStore"/> saves.</summary>
public sealed class Show
{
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
        Groups.Add(clone);
        copy.DefinitionId = clone.Id;
        return copy;
    }
}
