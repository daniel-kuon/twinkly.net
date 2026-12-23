namespace LightShow.Effects;

/// <summary>Effect output for one LED: linear color plus alpha (0 = leave what is below untouched).</summary>
public readonly record struct Rgba(float R, float G, float B, float A);
