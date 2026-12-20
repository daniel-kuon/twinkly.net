using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LightShow.Core;

namespace LightShow.Effects;

/// <summary>Renders colors for every LED. Animatable values live in <see cref="Params"/>; fixed configuration
/// goes in public properties of the concrete type. Concrete types must be registered with <see cref="EffectJson"/>.</summary>
public abstract class Effect
{
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public Dictionary<string, ParamValue> Params { get; } = new();

    /// <summary>Value of parameter <paramref name="name"/> now, or <paramref name="fallback"/> if it is not set.</summary>
    public float P(string name, EffectContext c, double localTime, float fallback) =>
        Params.TryGetValue(name, out var p) ? p.Eval(c, localTime) : fallback;

    /// <summary>Drop state carried between frames (called when playback restarts or seeks).</summary>
    public virtual void Reset() { }

    /// <param name="localTime">Seconds since this effect started.</param>
    /// <param name="below">Composite of the lower layers, for effects that modify what is under them.</param>
    /// <param name="output">One entry per LED, all zero on entry. Alpha 0 leaves the LED untouched.</param>
    public abstract void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output);
}

/// <summary>JSON settings for effects, layers, params and masks. Each concrete <see cref="Effect"/> type
/// is registered here under the name it is saved as.</summary>
public static class EffectJson
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<Type, string> Types = [];
    private static JsonSerializerOptions? _options;

    /// <summary>Options that know every effect type registered so far. Fetch on each use rather than caching:
    /// a later <see cref="Register{T}"/> produces a new instance.</summary>
    public static JsonSerializerOptions Options
    {
        get { lock (Gate) return _options ??= Build(); }
    }

    /// <param name="typeName">The "$type" value in saved files; never change it once shows have been saved.</param>
    public static void Register<T>(string typeName) where T : Effect
    {
        lock (Gate)
        {
            if (Types.FirstOrDefault(t => t.Value == typeName && t.Key != typeof(T)).Key is { } other)
                throw new ArgumentException($"Effect type name '{typeName}' is already used by {other.Name}.", nameof(typeName));
            Types[typeof(T)] = typeName;
            _options = null;
        }
    }

    internal static bool IsRegistered(Type effectType)
    {
        lock (Gate) return Types.ContainsKey(effectType);
    }

    private static JsonSerializerOptions Build()
    {
        JsonDerivedType[] derived = [.. Types.Select(t => new JsonDerivedType(t.Key, t.Value))];
        return new JsonSerializerOptions
        {
            IncludeFields = true, // System.Numerics.Vector3 exposes X/Y/Z as fields
            Converters = { new JsonStringEnumConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    info =>
                    {
                        if (info.Type != typeof(Effect)) return;
                        info.PolymorphismOptions = new JsonPolymorphismOptions
                        {
                            UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization,
                        };
                        foreach (var d in derived) info.PolymorphismOptions.DerivedTypes.Add(d);
                    },
                },
            },
        };
    }
}
