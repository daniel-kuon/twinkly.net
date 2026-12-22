using System.Text.Json;
using System.Text.RegularExpressions;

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
    /// <summary>The effects the user designed; <see cref="DesignedEffectInstance"/>s point at them.</summary>
    public List<DesignedEffect> Designs { get; set; } = [];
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

    /// <summary>Every effect in the show: the layers of the scenes, the clips of the timelines and of the groups, the layers
    /// of the designed effects. Lists and entries that are missing (null) are passed over.</summary>
    public IEnumerable<Effect> AllEffects() =>
        Each(Scenes).SelectMany(s => Each(s.Layers)).Select(l => l.Content)
            .Concat(Each(Each(Timelines).Concat(Each(Groups).Select(g => g.Content)))
                .SelectMany(t => Each(t.Tracks)).SelectMany(t => Each(t.Clips)).Select(c => c.Content))
            .Where(e => e != null)
            .Concat(Each(Designs).SelectMany(d => d.Contents));

    private static IEnumerable<T> Each<T>(IEnumerable<T?>? items) where T : class => (items ?? []).Where(x => x != null)!;

    /// <summary><paramref name="wanted"/> if no designed effect is called that (case ignored), else the first free one of
    /// "<paramref name="wanted"/> (2)", "… (3)" and so on.</summary>
    public string UniqueDesignName(string wanted)
    {
        string name = wanted;
        for (int n = 2; Each(Designs).Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)); n++) name = $"{wanted} ({n})";
        return name;
    }

    /// <summary>Renames parameter <paramref name="from"/> of <paramref name="design"/> to <paramref name="to"/> and carries
    /// everything that refers to it along: the name in the formulas of the design's layers (also as <c>name.r/.g/.b</c>),
    /// palette fields set to the parameter, the value every use of the design has for it, and what groups expose of it
    /// from a use inside them.</summary>
    /// <exception cref="ArgumentException">The design has no such parameter, or <paramref name="to"/> is not allowed (the
    /// message of <see cref="ParamScope.CheckName"/>). Nothing has changed then.</exception>
    public void RenameDesignParam(DesignedEffect design, string from, string to)
    {
        var parameter = design.Params?.Find(p => p?.Name == from)
                        ?? throw new ArgumentException($"The effect has no parameter '{from}'.", nameof(from));
        if (ParamScope.CheckName(to, design.Params!.Where(p => p != null && p != parameter).Select(p => p.Name)) is { } problem)
            throw new ArgumentException(problem);
        if (from == to) return;

        // The whole name only: not part of a longer name, not the ".r" of another color.
        var name = new Regex("(?<![A-Za-z0-9.])" + Regex.Escape(from) + "(?![A-Za-z0-9])");
        string? Renamed(string? formula) => formula == null ? null : name.Replace(formula, to);
        foreach (var effect in design.Contents)
        {
            if (effect is ExpressionEffect e)
                (e.Base, e.Channel1, e.Channel2, e.Channel3) = (Renamed(e.Base), Renamed(e.Channel1)!, Renamed(e.Channel2)!, Renamed(e.Channel3)!);
            if (effect is PaletteEffect p && p.PaletteName == PaletteEffect.ParamPrefix + from) p.PaletteName = PaletteEffect.ParamPrefix + to;
            foreach (var (key, value) in effect.Params.ToList())
                if (value is ExpressionParam formula) effect.Params[key] = new ExpressionParam(Renamed(formula.Expression)!);
        }

        foreach (var use in AllEffects().OfType<DesignedEffectInstance>().Where(u => u.DefinitionId == design.Id))
        {
            Move(use.Params);
            Move(use.Colors);
            Move(use.Palettes);
        }
        // What a group lets its copies set of a use inside it is found by the parameter's name as well.
        foreach (var group in Each(Groups))
        {
            var uses = Each(Each(group.Content?.Tracks).SelectMany(t => Each(t.Clips)))
                .Where(c => c.Content is DesignedEffectInstance u && u.DefinitionId == design.Id).Select(c => c.Id).ToHashSet();
            for (int i = 0; i < (group.Exposed?.Count ?? 0); i++)
                if (group.Exposed![i] is { } e && e.ParamName == from && uses.Contains(e.ClipId))
                    group.Exposed[i] = e with { ParamName = to };
        }
        parameter.Name = to;

        void Move<T>(Dictionary<string, T> values)
        {
            if (values.Remove(from, out var value)) values[to] = value;
        }
    }
}
