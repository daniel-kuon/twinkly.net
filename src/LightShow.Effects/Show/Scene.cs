namespace LightShow.Effects;

/// <summary>A look that runs for as long as it is selected: a stack of layers without a time axis.</summary>
public sealed class Scene
{
    public string Name { get; set; } = "";
    public List<Layer> Layers { get; set; } = [];
}
