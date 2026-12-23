using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

/// <summary>A modifier's memory horizon is not part of a saved show; a Trail that never fades (horizon +infinity) must save, bake and play in groups.</summary>
public class MemoryHorizonNotSerializedTests
{
    private static Timeline EndlessTrail(double duration = 100) => Kit.Timeline(
        Kit.Track(0, Kit.Clip(new Sparkle { Color = Rgb.White }.With(("density", 0.5f)), duration: duration)),
        Kit.Track(1, Kit.Clip(new Trail().With(("decay", 1f)), duration: duration)));

    [Fact]
    public void Save_TrailThatNeverFades_Succeeds_WithoutMemorySeconds()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "show.json");
            ShowStore.Save(new Show { Timelines = { EndlessTrail() } }, path);
            Assert.DoesNotContain("MemorySeconds", File.ReadAllText(path));
            Assert.IsType<Trail>(ShowStore.Load(path).Timelines[0].Tracks[1].Clips[0].Content);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Json_OfEveryModifier_HasNoMemorySeconds()
    {
        EffectRegistry.EnsureRegistered();
        foreach (Effect m in new Effect[] { new Gravity(), new Drift(), new Spread(), new Trail() })
            Assert.DoesNotContain("MemorySeconds", JsonSerializer.Serialize(m, EffectJson.Options));
    }

    [Fact]
    public void Bake_WithTrailThatNeverFades_Works()
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "", "A", 40, ColorFormat.Rgb)]);
        for (int i = 0; i < inst.Leds.Count; i++) inst.Leds[i].Position = new Vector3(0, i * 0.03f, 0);
        var show = new Show { Timelines = { EndlessTrail() } };

        var frames = Baker.Render(new ShowRenderer(show, LedGeometry.From(inst)), show.Timelines[0], 0, 1, 15, inst, 3382);
        Assert.Contains(frames["a"], f => f.Any(c => c != Rgb.Black));
    }

    [Fact]
    public void Group_WithTrailThatNeverFades_Renders()
    {
        var show = new Show();
        show.Groups.Add(new GroupDefinition { Id = "g", Length = 100, Content = EndlessTrail() });
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(new GroupInstanceEffect { DefinitionId = "g" })));
        var g = Kit.Line();

        Assert.Contains(new ShowRenderer(show, g).Play(t, 1, 30, g), c => c != Rgb.Black);
    }

    private sealed class Counting : Effect
    {
        public int Renders;
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) => Renders++;
    }

    [Fact]
    public void Seek_WithInfiniteMemory_ReplaysFromTheClipStart()
    {
        var counter = new Counting();
        var t = Kit.Timeline(
            Kit.Track(0, Kit.Clip(counter, start: 0, duration: 100)),
            Kit.Track(1, Kit.Clip(new Trail().With(("decay", 1f)), start: 7, duration: 50)));
        var g = Kit.Line();
        var r = new ShowRenderer(new Show(), g);
        r.At(t, 0, g);

        int before = counter.Renders;
        r.At(t, 10, g); // both clips are active; the earliest starts at 0, so all 10 s are replayed
        Assert.InRange(counter.Renders - before, 10 * 60 - 2, 10 * 60 + 2);
    }
}

public class GeometryThreadSafetyTests
{
    [Fact]
    public void FirstUse_From8ThreadsAtOnce_GivesTheSameAnswersAsOneThread()
    {
        var random = new Random(3);
        var inst = new Installation();
        for (int i = 0; i < 3000; i++)
            inst.Leds.Add(new Led
            {
                Ref = new LedRef("a", i),
                Position = new Vector3(random.NextSingle(), random.NextSingle() * 2, random.NextSingle()),
            });
        var queries = Enumerable.Range(0, 40)
            .Select(_ => new Vector3(random.NextSingle() * 1.4f - 0.2f, random.NextSingle() * 2.4f - 0.2f, random.NextSingle() * 1.4f - 0.2f)).ToArray();
        var calm = LedGeometry.From(inst);
        var expected = queries.Select(calm.Nearest).ToArray();

        for (int round = 0; round < 100; round++)
        {
            var g = LedGeometry.From(inst); // nothing built yet
            using var start = new Barrier(8);
            var answers = new int[8][];
            var neighbors = new int[8][][];
            var failures = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            var threads = Enumerable.Range(0, 8).Select(n => new Thread(() =>
            {
                try
                {
                    start.SignalAndWait();
                    // Staggered, so some threads are already searching while others still build.
                    Thread.SpinWait(n * 2000);
                    answers[n] = [.. queries.Select(g.Nearest)];
                    if (round < 3) neighbors[n] = g.Neighbors;
                }
                catch (Exception e) { failures.Add(e); }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());

            Assert.Empty(failures);
            foreach (var a in answers) Assert.Equal(expected, a);
            if (round < 3)
                foreach (var n in neighbors) Assert.Equal(calm.Neighbors, n);
        }
    }
}

public class BakeUnregisteredEffectTests
{
    /// <summary>Never registered with <see cref="EffectJson"/>.</summary>
    private sealed class HomeMadeEffect : Effect
    {
        public override void Render(EffectContext c, double localTime, ReadOnlySpan<Rgb> below, Span<Rgba> output) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bake_UnregisteredEffect_ThrowsNamingTheType(bool elsewhereInTheShow)
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "", "A", 10, ColorFormat.Rgb)]);
        var homeMade = Kit.Timeline(Kit.Track(0, Kit.Clip(new HomeMadeEffect())));
        var show = new Show();
        if (elsewhereInTheShow) show.Scenes.Add(new Scene { Layers = { new Layer { Content = new HomeMadeEffect() } } });
        var t = elsewhereInTheShow ? Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Red)))) : homeMade;

        var e = Assert.Throws<InvalidOperationException>(() =>
            Baker.Render(new ShowRenderer(show, LedGeometry.From(inst)), t, 0, 1, 10, inst, 100));
        Assert.Contains(nameof(HomeMadeEffect), e.Message);
    }

    [Fact]
    public void Bake_UnregisteredEffectAsALayerOfADesignedEffect_ThrowsNamingTheType()
    {
        var inst = Installation.CreateUnscanned([new DeviceInfo("a", "virtual", "", "A", 10, ColorFormat.Rgb)]);
        var show = new Show { Designs = { new DesignedEffect { Layers = { new Layer { Content = new HomeMadeEffect() } } } } };

        var e = Assert.Throws<InvalidOperationException>(() => Baker.Render(
            new ShowRenderer(show, LedGeometry.From(inst)), Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Red)))), 0, 1, 10, inst, 100));
        Assert.Contains("Cannot bake", e.Message);
        Assert.Contains(nameof(HomeMadeEffect), e.Message);
    }
}

/// <summary>Files from elsewhere may say "null" where this program writes an empty list.</summary>
public class ExplicitJsonNullTests
{
    private static readonly JsonSerializerOptions Fields = new() { IncludeFields = true };

    private static Installation Install(string deviceGroupsJson) => JsonSerializer.Deserialize<Installation>($$"""
        {
          "Devices": [ { "Id": "a", "PixelCount": 2 }, { "Id": "b", "PixelCount": 2 } ],
          "DeviceGroups": {{deviceGroupsJson}},
          "Leds": [
            { "Ref": { "DeviceId": "a", "LocalIndex": 0 }, "Position": { "X": 0, "Y": 0, "Z": 0 } },
            { "Ref": { "DeviceId": "b", "LocalIndex": 0 }, "Position": { "X": 0, "Y": 1, "Z": 0 } }
          ]
        }
        """, Fields)!;

    private static float[] Weights(string maskJson, LedGeometry g)
    {
        var mask = JsonSerializer.Deserialize<Mask>(maskJson, EffectJson.Options)!;
        return [.. Enumerable.Range(0, g.Count).Select(i => mask.Weight(g, i))];
    }

    [Fact]
    public void Geometry_FromInstallationWithNullDeviceGroups_HasNoGroups()
    {
        var g = LedGeometry.From(Install("null"));
        Assert.Empty(g.DeviceGroups);
        Assert.Equal([0f, 0f], Weights("""{ "$type": "deviceGroup", "GroupName": "left" }""", g));
    }

    [Fact]
    public void Geometry_FromInstallationWithNullGroupList_TreatsTheGroupAsEmpty()
    {
        var g = LedGeometry.From(Install("""{ "left": null, "right": ["b", null] }"""));
        Assert.Empty(g.DeviceGroups["left"]);
        Assert.Equal([0f, 0f], Weights("""{ "$type": "deviceGroup", "GroupName": "left" }""", g));
        Assert.Equal([0f, 1f], Weights("""{ "$type": "deviceGroup", "GroupName": "right" }""", g));
        Assert.Equal([0f, 0f], Weights("""{ "$type": "deviceGroup", "GroupName": null }""", g));
    }

    [Fact]
    public void Masks_WithNullLists_CountAsEmpty()
    {
        var g = LedGeometry.From(Install("{}"));
        Assert.Equal([0f, 0f], Weights("""{ "$type": "deviceSet", "DeviceIds": null }""", g)); // no devices: nothing
        Assert.Equal([1f, 1f], Weights("""{ "$type": "all", "Masks": null }""", g));           // no masks: everything
        Assert.Equal([0f, 1f], Weights("""{ "$type": "all", "Masks": [ null, { "$type": "deviceSet", "DeviceIds": ["b"] } ] }""", g));
    }
}
