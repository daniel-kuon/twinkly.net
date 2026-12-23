namespace LightShow.Effects;

/// <summary>One effect placed on a <see cref="Track"/> for a stretch of time.</summary>
public sealed class Clip
{
    /// <summary>Stable name for references from <see cref="ExposedParam"/>; unique within its timeline.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Seconds from the start of the timeline.</summary>
    public double Start { get; set; }
    public double Duration { get; set; }
    /// <summary>Seconds over which the clip fades in at its start, and out at its end.</summary>
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }
    public required Effect Content { get; set; }
    /// <summary>The clip stands for a layer of a scene, which has no length its keys could stretch to
    /// (<see cref="KeyframeParam.Length"/>). Not saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Endless { get; init; }
    /// <summary>For a <see cref="Modifier"/>: the <see cref="Track.Id"/>s of the tracks it changes, wherever they are; the other
    /// tracks stay as they are. Null: everything below it.</summary>
    public List<string>? AppliesTo { get; set; }

    /// <summary>0..1 multiplier on the clip's alpha from its fades, <paramref name="localTime"/> seconds after its start.</summary>
    public float FadeAt(double localTime)
    {
        double fade = 1;
        if (FadeIn > 0) fade = Math.Min(fade, localTime / FadeIn);
        if (FadeOut > 0) fade = Math.Min(fade, (Duration - localTime) / FadeOut);
        return (float)Math.Clamp(fade, 0, 1);
    }
}
