using System.Numerics;
using LightShow.App.Controls;
using LightShow.Core;
using LightShow.Effects;

namespace LightShow.App.Pages;

/// <summary>The places of an effect that can be dragged in the view (the center of a Sphere Pulse, Ripples, Beat Burst
/// or Sphere, and every ball of Balls), and the LEDs it can reach.</summary>
public static class PositionHandles
{
    /// <summary>What the status says when a drag could not set a coordinate.</summary>
    public const string Refused = "This position follows a formula or the music; change it in the parameters.";

    /// <summary>One handle per position of the layer's effect, where it is <paramref name="localTime"/> seconds after the
    /// effect started (in silence), in meters. Null if the effect has no position or there is no geometry to place it in.</summary>
    public static IReadOnlyList<ViewHandle>? Of(LayerViewModel? layer, LedGeometry? geometry, double localTime)
    {
        if (layer == null || geometry == null) return null;
        var effect = layer.Layer.Content;
        var context = new EffectContext { Geometry = geometry };
        Vector3 At(string prefix, CoordinateUnit unit) => Units.ToMeters(new Vector3(effect.P(prefix + "x", context, localTime, 0.5f),
            effect.P(prefix + "y", context, localTime, 0.5f), effect.P(prefix + "z", context, localTime, 0.5f)), unit, geometry);
        float Number(string name) => effect.P(name, context, localTime, 0f);
        float Length(string name, CoordinateUnit unit) => Math.Max(Units.LengthToMeters(Number(name), unit, geometry), 0f);
        return effect switch
        {
            Balls balls => [.. Enumerable.Range(1, balls.Colors.Count).Select(k => new ViewHandle(At($"{k}.", balls.Unit), $"Ball {k}", balls.Colors[k - 1],
                Length($"{k}.radius", balls.Unit), Length($"{k}.inner", balls.Unit)))],
            SphereEffect sphere => [Sphere(sphere)],
            SpherePulse or Ripples or BeatBurst => [new ViewHandle(At("", CoordinateUnit.Percent), "Center", Rgb.White)],
            _ => null,
        };

        ViewHandle Sphere(SphereEffect sphere)
        {
            float radius = Length("radius", sphere.Unit), half = sphere.Shell ? radius * Math.Clamp(Number("softness"), 0f, 1f) / 2f : 0f; // a shell lies around the surface
            return new ViewHandle(At("", sphere.Unit), "Center", Rgb.White, radius + half, sphere.Shell ? radius - half : 0f);
        }
    }

    /// <summary>The LEDs the layer's effect can reach: those inside its masks and, for Balls and Sphere, inside one of
    /// <paramref name="handles"/> (from <see cref="Of"/>). Null if nothing limits it: it reaches all of them.</summary>
    public static IReadOnlyList<bool>? Area(LayerViewModel? layer, LedGeometry? geometry, IReadOnlyList<ViewHandle>? handles)
    {
        if (layer == null || geometry == null) return null;
        var mask = layer.Layer.Mask;
        var balls = layer.Layer.Content is Balls or SphereEffect ? handles : null;
        if (mask == null && balls == null) return null;
        var area = new bool[geometry.Count];
        for (int i = 0; i < area.Length; i++)
        {
            var at = geometry.Position[i];
            area[i] = (mask == null || mask.Weight(geometry, i) > 0f)
                      && (balls == null || balls.Any(b => Vector3.Distance(at, b.Position) is var d && d <= b.Radius && (b.Inner <= 0f || d >= b.Inner)));
        }
        return Array.TrueForAll(area, reached => reached) ? null : area;
    }

    /// <summary>Puts the handle with that index at <paramref name="meters"/>, <paramref name="localTime"/> seconds after the
    /// effect started (<see cref="ParamViewModel.SetAt"/>): x, y and z, or with <paramref name="flat"/> (a wall) x and y only.</summary>
    /// <returns>False if a coordinate was left alone: it follows a formula or the music.</returns>
    public static bool Move(LayerViewModel layer, LedGeometry geometry, int index, Vector3 meters, double localTime, bool flat)
    {
        var effect = layer.Layer.Content;
        var unit = effect switch { Balls balls => balls.Unit, SphereEffect sphere => sphere.Unit, _ => CoordinateUnit.Percent };
        var stored = unit == CoordinateUnit.Meters ? meters : Units.ToNormalized(meters, CoordinateUnit.Meters, geometry);
        IReadOnlyList<ParamViewModel> all = effect is not Balls ? layer.Params : index >= 0 && index < layer.Balls.Count ? layer.Balls[index].Params : [];
        bool ok = true;
        for (int axis = 0; axis < (flat ? 2 : 3); axis++)
        {
            string label = axis switch { 0 => "x", 1 => "y", _ => "z" };
            ok &= all.FirstOrDefault(p => p.Label == ParamViewModel.Humanize(label))?.SetAt(localTime, axis switch { 0 => stored.X, 1 => stored.Y, _ => stored.Z }) ?? false;
        }
        return ok;
    }
}
