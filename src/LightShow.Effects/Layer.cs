namespace LightShow.Effects;

public enum BlendMode { Replace, Add }

/// <summary>One effect in the stack, with how it is combined with the layers below it.</summary>
public sealed class Layer
{
    public required Effect Content { get; set; }
    public BlendMode Blend { get; set; }
    public float Opacity { get; set; } = 1f;
    public Mask? Mask { get; set; }
    /// <summary>Higher draws on top.</summary>
    public int Priority { get; set; }
    public bool Enabled { get; set; } = true;
}
