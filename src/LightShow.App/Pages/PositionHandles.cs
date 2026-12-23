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
        var context = new EffectContext { Geometry = geometry, Length = layer.Seconds };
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

    /// <summary>The outlines of the layer's masks that are a shape in the room, in meters: slices, height bands, boxes, spheres
    /// and angle sectors. Several masks each have their own. Null if there is none.</summary>
    /// <param name="flat">The view shows a wall straight on: outlines on the wall; none for what only cuts its depth.</param>
    public static IReadOnlyList<ViewLine>? MaskLines(LayerViewModel? layer, LedGeometry? geometry, bool flat)
    {
        if (layer?.Layer.Mask is not { } all || geometry is not { } g) return null;
        var lines = new List<ViewLine>();
        // The whole installation with a little room around it.
        var pad = (g.Max - g.Min) * 0.05f + new Vector3(0.01f);
        Vector3 low = g.Min - pad, high = g.Max + pad, middle = (g.Min + g.Max) / 2f;
        Add(all);
        return lines.Count == 0 ? null : lines;

        void Add(Mask? mask)
        {
            switch (mask)
            {
                case AllMask several:
                    foreach (var one in several.Masks ?? []) Add(one);
                    break;
                case HeightBandMask m:
                    Slab(Axis.Y, m.From, m.To, CoordinateUnit.Percent);
                    break;
                case SliceMask m when !(flat && m.Axis == Axis.Z):
                    Slab(m.Axis, m.Position - m.Thickness / 2f, m.Position + m.Thickness / 2f, m.Unit);
                    break;
                case BoxMask m:
                    Box(Units.ToMeters(m.Min, m.Unit, g), Units.ToMeters(m.Max, m.Unit, g));
                    break;
                case SphereMask m:
                    var center = flat ? m.Center with { Z = Units.ToNormalized(middle, CoordinateUnit.Meters, g) is var n && m.Unit == CoordinateUnit.Meters ? middle.Z : n.Z } : m.Center;
                    float away = m.Center.Z - center.Z, cut = MathF.Sqrt(m.Radius * m.Radius - away * away); // flat: where it cuts the wall
                    if (!(cut > 0f)) break;
                    Ring(a => new Vector3(MathF.Cos(a), MathF.Sin(a), 0));
                    if (flat) break;
                    Ring(a => new Vector3(MathF.Cos(a), 0, MathF.Sin(a)));
                    Ring(a => new Vector3(0, MathF.Cos(a), MathF.Sin(a)));
                    void Ring(Func<float, Vector3> at) => Arc(0, MathF.Tau, a => Units.ToMeters(center + at(a) * cut, m.Unit, g));
                    break;
                case AngleSectorMask m when !flat:
                    float from = m.FromRad, to = m.ToRad < from ? m.ToRad + MathF.Tau : m.ToRad, reach = MathF.Max(high.X - low.X, high.Z - low.Z) / 2f;
                    if (!float.IsFinite(to - from)) break;
                    Vector3 Rim(float a, float y) => new(middle.X + reach * MathF.Cos(a), y, middle.Z + reach * MathF.Sin(a));
                    foreach (float y in (float[])[low.Y, high.Y])
                    {
                        Arc(from, to, a => Rim(a, y));
                        foreach (float side in (float[])[from, to]) lines.Add(new ViewLine(middle with { Y = y }, Rim(side, y)));
                    }
                    foreach (float side in (float[])[from, to]) lines.Add(new ViewLine(Rim(side, low.Y), Rim(side, high.Y)));
                    lines.Add(new ViewLine(middle with { Y = low.Y }, middle with { Y = high.Y }));
                    break;
            }
        }

        void Slab(Axis axis, float from, float to, CoordinateUnit unit)
        {
            Vector3 a = Units.ToMeters(new Vector3(from), unit, g), b = Units.ToMeters(new Vector3(to), unit, g);
            Box(axis switch { Axis.X => low with { X = a.X }, Axis.Y => low with { Y = a.Y }, _ => low with { Z = a.Z } },
                axis switch { Axis.X => high with { X = b.X }, Axis.Y => high with { Y = b.Y }, _ => high with { Z = b.Z } });
        }

        // No bigger than the installation: what lies outside holds no LEDs.
        void Box(Vector3 a, Vector3 b)
        {
            (a, b) = (Vector3.Clamp(a, low, high), Vector3.Clamp(b, low, high));
            Vector3 Corner(int k) => new((k & 1) == 0 ? a.X : b.X, (k & 2) == 0 ? a.Y : b.Y, flat ? middle.Z : (k & 4) == 0 ? a.Z : b.Z);
            for (int k = 0; k < (flat ? 4 : 8); k++)
                foreach (int bit in (int[])[1, 2, 4])
                    if ((k & bit) == 0 && !(flat && bit == 4)) lines.Add(new ViewLine(Corner(k), Corner(k | bit)));
        }

        void Arc(float from, float to, Func<float, Vector3> at)
        {
            const int steps = 32;
            for (int i = 0; i < steps; i++) lines.Add(new ViewLine(at(from + (to - from) * i / steps), at(from + (to - from) * (i + 1) / steps)));
        }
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
