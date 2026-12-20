namespace LightShow.Effects;

/// <summary>What a group copy does once its clip is longer than the group.</summary>
public enum GroupTimeMode
{
    /// <summary>Start over.</summary>
    Loop,
    /// <summary>Show nothing.</summary>
    Crop,
    /// <summary>Play slower or faster so the group fills the clip exactly.</summary>
    Stretch,
}

/// <summary>Makes one parameter inside a group adjustable per copy.</summary>
/// <param name="Name">What the parameter is called on the copies (key of <see cref="GroupInstanceEffect.Overrides"/>).</param>
/// <param name="ClipId">The clip inside the group whose parameter this is.</param>
public sealed record ExposedParam(string Name, string ClipId, string ParamName);

/// <summary>A reusable piece of timeline. Every <see cref="GroupInstanceEffect"/> pointing at it plays the current content,
/// so editing the definition changes all copies.</summary>
public sealed class GroupDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Seconds.</summary>
    public double Length { get; set; }
    public Timeline Content { get; set; } = new();
    public List<ExposedParam> Exposed { get; set; } = [];
}
