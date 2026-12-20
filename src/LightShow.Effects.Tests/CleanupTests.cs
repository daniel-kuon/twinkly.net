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
