using System.Text.Json;
using System.Text.Json.Serialization;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>One use of a <see cref="DesignedEffect"/> of the show, with its own values for the design's parameters.
/// Needs <see cref="EffectContext.Renderer"/>, so it only draws when rendered by a <see cref="ShowRenderer"/>. LEDs the
/// design leaves untouched stay transparent. Number values are in <see cref="Effect.Params"/>, by <see cref="DesignParam.Name"/>;
/// a parameter without a value here takes the design's default.</summary>
public sealed class DesignedEffectInstance : Effect
{
    public const string MissingDesign = "A clip or layer uses a designed effect that is not in this show; it draws nothing.";
    public const string NestedDesign = "A designed effect inside another designed effect draws nothing.";

    public string DefinitionId { get; set; } = "";
    /// <summary>Values of color parameters, by <see cref="DesignParam.Name"/>.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, Rgb> Colors { get; } = new();
    /// <summary>Palette names chosen for palette parameters, by <see cref="DesignParam.Name"/>.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, string> Palettes { get; } = new();

    // Each use draws its own private duplicate of the design's layers: effects remember things while they render (compiled
    // formulas, phases, trails), which two uses, or the preview and the lights, must not share.
    // The duplicate is rebuilt when the design's layers were edited, checked once per output frame (or less often:
    // ShowRenderer.DesignCheckEvery). Editing anything else
    // of the design (its name, a parameter's label, default or range) keeps it, so trails inside carry on.
    private string? _source;
    private long _checkedFrame;
    private ShowRenderer? _owner;
    private List<Layer> _layers = [];

    public override void Reset()
    {
        foreach (var layer in _layers) layer.Content.Reset();
    }

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        if (c.Renderer is not { } owner) return;
        if (c.Design != null)
        {
            owner.Warn(NestedDesign);
            return;
        }
        if (owner.Show.Designs?.Find(d => d?.Id == DefinitionId) is not { } design)
        {
            owner.Warn(MissingDesign);
            return;
        }

        if (_source == null || !ReferenceEquals(owner, _owner) || owner.Frame != _checkedFrame && owner.Frame % Math.Max(1, owner.DesignCheckEvery) == 0)
        {
            _checkedFrame = owner.Frame;
            string json = design.Layers is { } layers ? owner.Json(layers) : "[]";
            if (json != _source || !ReferenceEquals(owner, _owner))
            {
                (_source, _owner) = (json, owner);
                _layers = [.. JsonSerializer.Deserialize<List<Layer>>(json, ShowStore.Options)!.Where(l => l?.Content != null)];
            }
        }

        // Slot by slot in the order of the scope's slots (the parameter list); a name used twice keeps the first palette.
        var scope = design.Scope;
        float[] slots = new float[scope.Slots.Count];
        var palettes = new Dictionary<string, string>();
        int next = 0;
        foreach (var p in design.UsableParams) // what the scope was made from
        {
            switch (p.Type)
            {
                case DesignParamType.Number when next < slots.Length:
                    float value = Params.TryGetValue(p.Name, out var set) && set != null ? set.Eval(c, localTime) : p.Default;
                    if (!float.IsFinite(value)) value = 0f;
                    slots[next++] = p.Min < p.Max ? Math.Clamp(value, p.Min, p.Max) : value;
                    break;
                case DesignParamType.Color when next + 2 < slots.Length:
                    var color = Colors.TryGetValue(p.Name, out var own) ? own : p.Color;
                    (slots[next], slots[next + 1], slots[next + 2]) = (color.R, color.G, color.B);
                    next += 3;
                    break;
                case DesignParamType.Palette:
                    palettes.TryAdd(p.Name, Palettes.GetValueOrDefault(p.Name) ?? p.Palette ?? "");
                    break;
            }
        }

        // The values are those of this moment. An inner speed that adds itself up over the time played (CatalogEffect.Phase)
        // also reads them for the moments before: exact for fixed values, approximate after a jump back for moving ones.
        Compositor.ComposeRgba(_layers.Select(l => (l, localTime)), new EffectContext
        {
            Time = c.Time, Dt = c.Dt, Length = c.Length, Geometry = c.Geometry, Music = c.Music, MusicAt = c.MusicAt, Seed = c.Seed, Renderer = owner,
            Design = new DesignValues(scope, slots, palettes),
        }, output);
    }
}
