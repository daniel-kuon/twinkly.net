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
    /// <summary>Show the effect as white light: every LED keeps its brightness (that of its brightest channel) but loses its color,
    /// so devices with white LEDs light those instead of mixing red, green and blue.</summary>
    public bool WhiteLight { get; set; }
    /// <summary>Seconds the clip lasts that this layer stands for; 0 for a layer of a scene or a designed effect.</summary>
    internal double Seconds { get; init; }
}
