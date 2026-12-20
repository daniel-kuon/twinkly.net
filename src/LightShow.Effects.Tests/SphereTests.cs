using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class SphereTests
{
    private static readonly LedGeometry G = CatalogTests.Cone();
    private static readonly Vector3 Middle = (G.Min + G.Max) / 2f; // meters
    private static readonly float Longest = MathF.Max(G.Max.X - G.Min.X, MathF.Max(G.Max.Y - G.Min.Y, G.Max.Z - G.Min.Z));

    private static SphereEffect Sphere(Vector3 center, float radius, float softness, CoordinateUnit unit, bool shell = false)
    {
        var e = new SphereEffect { Unit = unit, Shell = shell };
        e.Params["x"] = new ConstantParam(center.X);
        e.Params["y"] = new ConstantParam(center.Y);
        e.Params["z"] = new ConstantParam(center.Z);
        e.Params["radius"] = new ConstantParam(radius);
        e.Params["softness"] = new ConstantParam(softness);
        return e;
    }

    private static float[] Alpha(Effect e, double time = 0)
    {
        var output = new Rgba[G.Count];
        e.Render(new EffectContext { Geometry = G, Time = time }, time, new Rgb[G.Count], output);
        return [.. output.Select(px => px.A)];
    }

    private static float Dist(int i) => Vector3.Distance(G.Position[i], Middle);
    private static int[] Where(Func<int, bool> pick) => [.. Enumerable.Range(0, G.Count).Where(pick)];

    [Fact]
    public void Sphere_LightsOnlyInside()
    {
        var a = Alpha(Sphere(Middle, 0.3f, 0f, CoordinateUnit.Meters));
        var inside = Where(i => Dist(i) <= 0.3f);
        Assert.InRange(inside.Length, 1, G.Count - 1);
        Assert.Equal(inside, Where(i => a[i] > 0f));
        Assert.All(inside, i => Assert.Equal(1f, a[i]));
    }

    [Fact]
    public void Sphere_Softness_FallsOff()
    {
        var a = Alpha(Sphere(Middle, 0.6f, 0.5f, CoordinateUnit.Meters)); // full up to 0.3 m, fading out up to 0.6 m
        var core = Where(i => Dist(i) < 0.29f);
        var edge = Where(i => Dist(i) is > 0.31f and < 0.59f);
        Assert.NotEmpty(core);
        Assert.True(edge.Length > 5);
        Assert.All(core, i => Assert.Equal(1f, a[i]));
        Assert.All(edge, i => Assert.InRange(a[i], 0.0001f, 0.9999f));
        Assert.All(Where(i => Dist(i) > 0.6f), i => Assert.Equal(0f, a[i]));
        // Farther from the center is never brighter.
        var byDistance = edge.OrderBy(Dist).ToArray();
        for (int k = 1; k < byDistance.Length; k++) Assert.True(a[byDistance[k]] <= a[byDistance[k - 1]]);
    }

    [Fact]
    public void Sphere_Shell_HollowInside()
    {
        // Shell 0.5 × 0.4 = 0.2 m thick around the 0.4 m surface: lit between 0.3 and 0.5 m only.
        var a = Alpha(Sphere(Middle, 0.4f, 0.5f, CoordinateUnit.Meters, shell: true));
        var hollow = Where(i => Dist(i) < 0.29f);
        Assert.NotEmpty(hollow);
        Assert.All(hollow, i => Assert.Equal(0f, a[i]));
        Assert.All(Where(i => Dist(i) > 0.51f), i => Assert.Equal(0f, a[i]));
        var surface = Where(i => MathF.Abs(Dist(i) - 0.4f) < 0.02f);
        Assert.NotEmpty(surface);
        Assert.All(surface, i => Assert.True(a[i] > 0.8f));
        // The same sphere, solid, does light the middle.
        var solid = Alpha(Sphere(Middle, 0.4f, 0.5f, CoordinateUnit.Meters));
        Assert.All(hollow, i => Assert.True(solid[i] > 0f));
    }

    [Fact]
    public void Sphere_KeyframedCenter_Moves()
    {
        var e = Sphere(new Vector3(0f, 0.5f, 0.5f), 0.3f, 0.2f, CoordinateUnit.Percent);
        e.Params["x"] = new KeyframeParam([new Keyframe(0, 0f), new Keyframe(2, 1f)]);

        float CentroidX(double time)
        {
            var a = Alpha(e, time);
            Assert.Contains(a, v => v > 0f);
            return Enumerable.Range(0, G.Count).Sum(i => a[i] * G.Position[i].X) / a.Sum();
        }

        float start = CentroidX(0), mid = CentroidX(1), end = CentroidX(2);
        Assert.True(start < mid - 0.1f && mid < end - 0.1f, $"{start} {mid} {end}");
    }

    [Fact]
    public void Sphere_PercentVsMeters_Equivalent()
    {
        var center = new Vector3(0.3f, 0.6f, 0.5f);
        var percent = Alpha(Sphere(center, 0.2f, 0.3f, CoordinateUnit.Percent));
        var meters = Alpha(Sphere(Units.FromNormalized(center, CoordinateUnit.Meters, G), 0.2f * Longest, 0.3f, CoordinateUnit.Meters));
        Assert.Contains(percent, v => v > 0f);
        Assert.Contains(percent, v => v == 0f);
        for (int i = 0; i < G.Count; i++) Assert.Equal(percent[i], meters[i], 3);
    }

    [Fact]
    public void Sphere_PercentRadius_StaysRoundInMeters()
    {
        // The cone is 1.5 m high and about 1 m wide: a percent radius is a share of the longest side on every axis.
        var a = Alpha(Sphere(new Vector3(0.5f), 0.2f, 0f, CoordinateUnit.Percent));
        Assert.Equal(Where(i => Dist(i) <= 0.2f * Longest), Where(i => a[i] > 0f));
    }

    [Fact]
    public void Units_ConvertAgainstTheBoundingBox()
    {
        Assert.Equal(1.5f, Longest, 3);
        var p = new Vector3(0.25f, 0.5f, 1f);
        var m = Units.FromNormalized(p, CoordinateUnit.Meters, G);
        Assert.Equal(G.Min + p * (G.Max - G.Min), m);
        Assert.Equal(0.75f, m.Y, 3);
        var back = Units.ToNormalized(m, CoordinateUnit.Meters, G);
        Assert.Equal(p.X, back.X, 4);
        Assert.Equal(p.Y, back.Y, 4);
        Assert.Equal(p.Z, back.Z, 4);
        Assert.Equal(0.2f, Units.LengthToNormalized(0.3f, CoordinateUnit.Meters, G), 3);

        // Percent is the normalized space itself.
        Assert.Equal(p, Units.ToNormalized(p, CoordinateUnit.Percent, G));
        Assert.Equal(p, Units.FromNormalized(p, CoordinateUnit.Percent, G));
        Assert.Equal(0.3f, Units.LengthToNormalized(0.3f, CoordinateUnit.Percent, G));

        // Every LED's scanned position maps to its normalized one.
        for (int i = 0; i < G.Count; i += 37)
            Assert.True(Vector3.Distance(G.Normalized[i], Units.ToNormalized(G.Position[i], CoordinateUnit.Meters, G)) < 1e-4f);
    }

    [Fact]
    public void Units_FlatOrEmptyInstallation_NeverNaN()
    {
        var inst = new Installation();
        var empty = LedGeometry.From(inst);
        inst.Leds.Add(new Led { Ref = new LedRef("a", 0), Position = new Vector3(1, 2, 3) });
        foreach (var g in new[] { empty, LedGeometry.From(inst) })
        {
            var n = Units.ToNormalized(new Vector3(1, 2, 3), CoordinateUnit.Meters, g);
            Assert.Equal(new Vector3(0.5f), n);
            Assert.Equal(0f, Units.LengthToNormalized(1f, CoordinateUnit.Meters, g));
            var output = new Rgba[g.Count];
            new SphereEffect().Render(new EffectContext { Geometry = g }, 0, new Rgb[g.Count], output);
            Assert.All(output, px => Assert.True(float.IsFinite(px.A)));
        }
    }

    [Fact]
    public void Masks_UnitDefaultsToPercent_OldJsonLoads()
    {
        static Mask Load(string json) => JsonSerializer.Deserialize<Mask>(json, EffectJson.Options)!;

        var sphere = Load("""{ "$type": "sphere", "Center": { "X": 0.5, "Y": 0.25, "Z": 0.75 }, "Radius": 0.2 }""");
        Assert.Equal(new SphereMask(new Vector3(0.5f, 0.25f, 0.75f), 0.2f), sphere);
        Assert.Equal(CoordinateUnit.Percent, ((SphereMask)sphere).Unit);

        var slice = Load("""{ "$type": "slice", "Axis": "Y", "Position": 0.5, "Thickness": 0.1 }""");
        Assert.Equal(new SliceMask(Axis.Y, 0.5f, 0.1f), slice);
        Assert.Equal(CoordinateUnit.Percent, ((SliceMask)slice).Unit);

        var box = Load("""{ "$type": "box", "Min": { "X": 0, "Y": 0, "Z": 0 }, "Max": { "X": 1, "Y": 0.5, "Z": 1 } }""");
        Assert.Equal(new BoxMask(Vector3.Zero, new Vector3(1, 0.5f, 1)), box);
        Assert.Equal(CoordinateUnit.Percent, ((BoxMask)box).Unit);

        // Percent masks still work in the normalized box, as before.
        Assert.Equal(Where(i => G.Normalized[i].Y <= 0.5f), Where(i => box.Weight(G, i) > 0f));
    }

    [Fact]
    public void Masks_MetersUnit_Works()
    {
        var sphere = new SphereMask(Middle, 0.3f, CoordinateUnit.Meters);
        var inside = Where(i => Dist(i) <= 0.3f);
        Assert.InRange(inside.Length, 1, G.Count - 1);
        Assert.Equal(inside, Where(i => sphere.Weight(G, i) > 0f));

        var slice = new SliceMask(Axis.Y, 0.75f, 0.3f, CoordinateUnit.Meters); // 0.6 m .. 0.9 m
        var slab = Where(i => G.Position[i].Y is >= 0.6f and <= 0.9f);
        Assert.InRange(slab.Length, 1, G.Count - 1);
        Assert.Equal(slab, Where(i => slice.Weight(G, i) > 0f));

        var box = new BoxMask(new Vector3(0f, 0f, -1f), new Vector3(1f, 0.5f, 1f), CoordinateUnit.Meters);
        var boxed = Where(i => G.Position[i].X >= 0f && G.Position[i].Y <= 0.5f);
        Assert.InRange(boxed.Length, 1, G.Count - 1);
        Assert.Equal(boxed, Where(i => box.Weight(G, i) > 0f));

        // The same numbers read as percent pick other LEDs.
        Assert.NotEqual(slab, Where(i => new SliceMask(Axis.Y, 0.75f, 0.3f).Weight(G, i) > 0f));
    }

    [Fact]
    public void SphereAndMasks_JsonRoundTrip()
    {
        var e = Sphere(new Vector3(0.1f, 0.2f, 0.3f), 0.4f, 0.5f, CoordinateUnit.Meters, shell: true);
        e.Color = new Rgb(1f, 0.5f, 0f);
        e.Params["x"] = new KeyframeParam([new Keyframe(0, 0f), new Keyframe(2, 1f)]);
        string json = JsonSerializer.Serialize<Effect>(e, EffectJson.Options);
        Assert.Contains("\"$type\":\"sphere\"", json);
        Assert.Contains("\"Unit\":\"Meters\"", json);
        var back = Assert.IsType<SphereEffect>(JsonSerializer.Deserialize<Effect>(json, EffectJson.Options));
        Assert.Equal(CoordinateUnit.Meters, back.Unit);
        Assert.True(back.Shell);
        Assert.Equal(e.Color, back.Color);
        Assert.Equal(json, JsonSerializer.Serialize<Effect>(back, EffectJson.Options));
        Assert.Equal(Alpha(e, 1), Alpha(back, 1));

        // An effect saved without a unit is in percent.
        var plain = Assert.IsType<SphereEffect>(JsonSerializer.Deserialize<Effect>("""{ "$type": "sphere" }""", EffectJson.Options));
        Assert.Equal(CoordinateUnit.Percent, plain.Unit);
        Assert.False(plain.Shell);

        Mask[] masks =
        [
            new SliceMask(Axis.Z, 0.5f, 0.1f, CoordinateUnit.Meters), new BoxMask(Vector3.Zero, Vector3.One, CoordinateUnit.Meters),
            new SphereMask(Vector3.One, 2, CoordinateUnit.Meters), new SphereMask(Vector3.One, 2),
        ];
        foreach (var mask in masks)
        {
            string maskJson = JsonSerializer.Serialize(mask, EffectJson.Options);
            Assert.Equal(mask, JsonSerializer.Deserialize<Mask>(maskJson, EffectJson.Options));
        }
    }

    [Fact]
    public void Sphere_IsInTheRegistry()
    {
        var info = EffectRegistry.All.Single(i => i.TypeName == "sphere");
        Assert.Equal(("Sphere", "Shape"), (info.DisplayName, info.Family));
        Assert.IsType<SphereEffect>(info.Create());
    }
}
