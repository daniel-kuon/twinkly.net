using System.Text.Json;
using System.Text.Json.Serialization;
using LightShow.Core;

namespace LightShow.Effects;

public enum DesignParamType { Number, Color, Palette }

/// <summary>A parameter a designed effect defines: its uses set a value for it, the design's formulas read it by
/// <see cref="Name"/> (see <see cref="ParamScope"/>).</summary>
public sealed class DesignParam
{
    /// <summary>The name formulas use (see <see cref="ParamScope.CheckName"/>).</summary>
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public string Description { get; set; } = "";
    public DesignParamType Type { get; set; }
    /// <summary>Number: the value of a use that sets none.</summary>
    public float Default { get; set; }
    /// <summary>Number: lowest value.</summary>
    public float Min { get; set; }
    /// <summary>Number: highest value.</summary>
    public float Max { get; set; } = 1f;
    /// <summary>Number: unit shown beside the value.</summary>
    public string Unit { get; set; } = "";
    /// <summary>Number: slider step.</summary>
    public float Step { get; set; } = 0.01f;
    /// <summary>Color: the default.</summary>
    public Rgb Color { get; set; } = Rgb.White;
    /// <summary>Palette: name of the default palette.</summary>
    public string Palette { get; set; } = "Rainbow";

    [JsonIgnore]
    public string Shown => Label.Length > 0 ? Label : Name;
}

/// <summary>An effect the user designed: a stack of layers plus the parameters its uses may set. Every
/// <see cref="DesignedEffectInstance"/> pointing at it draws the current layers, so editing the design changes all uses.
/// Stored in <see cref="Show.Designs"/>.</summary>
public sealed class DesignedEffect
{
    /// <summary>The picker group of designed effects.</summary>
    public const string Family = "My effects";
    /// <summary>Most parameters a design can have; any further ones are dropped when a show is loaded and are no formula names.</summary>
    public const int MaxParams = 64;
    internal const string NotAllowedInside = "A designed effect cannot contain group copies or other designed effects; take them out first.";
    private const string InfoPrefix = "design:";

    private sealed record Snapshot((string Name, DesignParamType Type)[] Key, ParamScope Scope);
    private Snapshot? _scope; // one reference, so another thread sees a key together with the scope made from it

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Drawn bottom-up like a <see cref="Scene"/>; each layer gets the time of the use. No group copies and no
    /// designed effects in here (see <see cref="FromLayers"/>).</summary>
    public List<Layer> Layers { get; set; } = [];
    public List<DesignParam> Params { get; set; } = [];

    /// <summary>The names the formulas of <see cref="Layers"/> may read. The same object for as long as every parameter keeps
    /// its name and type, so formulas compiled against it stay compiled while values, labels and ranges are edited.</summary>
    [JsonIgnore]
    public ParamScope Scope
    {
        get
        {
            var now = _scope;
            if (now != null)
            {
                int i = 0;
                bool same = true;
                foreach (var p in UsableParams)
                {
                    same = same && i < now.Key.Length && now.Key[i] == (p.Name, p.Type);
                    i++;
                }
                if (same && i == now.Key.Length) return now.Scope;
            }
            var usable = UsableParams.ToList();
            _scope = now = new Snapshot([.. usable.Select(p => (p.Name, p.Type))], new ParamScope(usable));
            return now.Scope;
        }
    }

    /// <summary>The parameters that count: the first <see cref="MaxParams"/>, without missing entries (a show built in code
    /// or read from a damaged file may hold null where a list or an entry should be).</summary>
    internal IEnumerable<DesignParam> UsableParams => (Params ?? []).Where(p => p?.Name != null).Take(MaxParams);

    /// <summary>The effects of <see cref="Layers"/>, without missing entries.</summary>
    internal IEnumerable<Effect> Contents => (Layers ?? []).Where(l => l?.Content != null).Select(l => l.Content);

    /// <summary>The entry of this design in the effect list; it creates uses with no values of their own.</summary>
    public EffectInfo ToInfo()
    {
        string id = Id;
        return new EffectInfo(InfoPrefix + id, Name ?? "", Family, Description is { Length: > 0 } ? Description : "Your own effect.",
            () => new DesignedEffectInstance { DefinitionId = id });
    }

    /// <summary>The <see cref="Id"/> of the design that <paramref name="info"/> was made from by <see cref="ToInfo"/>; null for any other entry.</summary>
    public static string? IdOf(EffectInfo info) =>
        info.TypeName.StartsWith(InfoPrefix, StringComparison.Ordinal) ? info.TypeName[InfoPrefix.Length..] : null;

    /// <summary>A new design called <paramref name="name"/> from copies of <paramref name="layers"/>, without parameters.</summary>
    /// <exception cref="ArgumentException">One of the layers is a group copy or a designed effect.</exception>
    public static DesignedEffect FromLayers(string name, IEnumerable<Layer> layers)
    {
        var source = layers.ToList();
        if (source.Any(l => l.Content is GroupInstanceEffect or DesignedEffectInstance)) throw new ArgumentException(NotAllowedInside);
        var options = ShowStore.Options;
        return new DesignedEffect { Name = name, Layers = JsonSerializer.Deserialize<List<Layer>>(JsonSerializer.Serialize(source, options), options)! };
    }
}
