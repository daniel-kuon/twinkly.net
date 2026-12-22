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
