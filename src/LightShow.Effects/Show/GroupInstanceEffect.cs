using System.Text.Json;
using System.Text.Json.Serialization;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Plays a <see cref="GroupDefinition"/> of the show. Needs <see cref="EffectContext.Renderer"/>, so it only
/// draws when rendered by a <see cref="ShowRenderer"/>. Lit parts of the group cover what is below; dark parts let it show through.</summary>
public sealed class GroupInstanceEffect : Effect
{
    public string DefinitionId { get; set; } = "";
    public GroupTimeMode TimeMode { get; set; }
    /// <summary>Values for this copy only, by <see cref="ExposedParam.Name"/>.</summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ParamValue> Overrides { get; } = new();

    /// <summary>Length of the clip this copy sits in, for <see cref="GroupTimeMode.Stretch"/>; set by <see cref="ShowRenderer"/>.
    /// 0 (not in a clip) plays at normal speed.</summary>
    internal double ClipDuration { get; set; }

    // Each copy plays its own private duplicate of the definition, so overrides and modifier memory are not shared between copies.
    private string? _source;
    private ShowRenderer? _owner, _player;
    private Timeline _content = new();
    private Rgb[] _frame = [];

    public override void Reset() => _source = null;

    public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output)
    {
        if (c.Renderer is not { Depth: < ShowRenderer.MaxGroupDepth } owner) return;
        if (owner.Show.Groups.Find(g => g.Id == DefinitionId) is not { } definition) return;

        double rate = TimeMode == GroupTimeMode.Stretch && ClipDuration > 0 ? definition.Length / ClipDuration : 1;
        double time = localTime * rate;
        if (TimeMode == GroupTimeMode.Crop && time >= definition.Length) return;
        if (TimeMode == GroupTimeMode.Loop && definition.Length > 0) time %= definition.Length;

        // ponytail: the definition is serialized every frame to notice edits. Cheap for small groups;
        // add a change counter to GroupDefinition if profiling shows it.
        var options = ShowStore.Options;
        string json = JsonSerializer.Serialize(definition, options);
        string source = json + JsonSerializer.Serialize(Overrides, options);
        if (source != _source || !ReferenceEquals(owner, _owner))
        {
            (_source, _owner) = (source, owner);
            var copy = JsonSerializer.Deserialize<GroupDefinition>(json, options)!;
            foreach (var (name, value) in Overrides)
                if (copy.Exposed.Find(e => e.Name == name) is { } exposed)
                    foreach (var clip in copy.Content.Tracks.SelectMany(t => t.Clips).Where(clip => clip.Id == exposed.ClipId))
                        clip.Content.Params[exposed.ParamName] = value;
            _content = copy.Content;
            _player = owner.Nested();
            _frame = new Rgb[output.Length];
        }

        // The group runs on its own clock; music history is looked up at the matching show time.
        _player!.MusicAt = c.MusicAt is { } musicAt ? t => musicAt(rate > 0 ? c.Time + (t - time) / rate : c.Time) : null;
        _player.RenderTimeline(_content, time, c.Music, _frame);
        for (int i = 0; i < output.Length; i++)
        {
            var color = _frame[i];
            float brightness = MathF.Max(color.R, MathF.Max(color.G, color.B));
            if (brightness > 0f) output[i] = Fx.Px(color * (1f / brightness), brightness);
        }
    }
}
