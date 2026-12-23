using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class ShowStoreRobustnessTests
{
    private static void WithFile(Action<string> test)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try { test(Path.Combine(dir, "show.json")); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Save_LeavesOnlyTheFile() => WithFile(path =>
    {
        ShowStore.Save(new Show(), path);
        ShowStore.Save(new Show { Scenes = { new Scene { Name = "Evening" } } }, path);
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Equal("Evening", ShowStore.Load(path).Scenes[0].Name);

        var analysis = Path.Combine(Path.GetDirectoryName(path)!, "song.json");
        MusicAnalysisStore.Save(new MusicAnalysis(), analysis);
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(path)!).Length);
    });

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{ \"Scenes\": 5 }")]
    [InlineData("{ \"Scenes\": [ { \"Layers\": [ { \"Content\": { \"$type\": \"noSuchEffect\" } } ] } ] }")]
    [InlineData("{ \"Scenes\": [ { \"Layers\": [ { \"Content\": { } } ] } ] }")]
    [InlineData("null")]
    [InlineData("")]
    public void Load_UnreadableFile_ThrowsInvalidData(string content) => WithFile(path =>
    {
        File.WriteAllText(path, content);
        var e = Assert.Throws<InvalidDataException>(() => ShowStore.Load(path));
        Assert.Contains(path, e.Message);
    });

    [Fact]
    public void Load_NewerVersion_ThrowsInvalidData() => WithFile(path =>
    {
        File.WriteAllText(path, "{ \"Version\": 7 }");
        var e = Assert.Throws<InvalidDataException>(() => ShowStore.Load(path));
        Assert.Contains("version 7", e.Message);
    });
}

public class KeyframeOrderTests
{
    private static float At(KeyframeParam p, double t) => p.Eval(null!, t);

    [Fact]
    public void Keys_AreSortedByTime()
    {
        var p = new KeyframeParam([new(4, 0), new(1, 10), new(3, 20)]);
        Assert.Equal([1.0, 3.0, 4.0], p.Keys.Select(k => k.Time));
        Assert.Equal(15f, At(p, 2));
        Assert.Equal(10f, At(p, 0));
        Assert.Equal(0f, At(p, 9));
    }

    [Fact]
    public void Keys_AtTheSameTime_AreAStep_TheLaterOneWins()
    {
        var p = new KeyframeParam([new(5, 2f), new(0, 1f), new(5, 3f)]);
        Assert.Equal(3, p.Keys.Count);
        Assert.Equal(2f, At(p, 4.999999), 3);
        Assert.Equal(3f, At(p, 5));
        Assert.Equal(3f, At(p, 6));
        Assert.Equal(7f, At(new KeyframeParam([new(1, 6f), new(1, 7f)]), 1));
    }

    [Fact]
    public void Eval_IsNeverNaN()
    {
        var p = new KeyframeParam([
            new(double.NaN, 1f), new(2, float.NaN), new(double.PositiveInfinity, 5f), new(0, 1f), new(1, 2f), new(1, 4f), new(3, float.PositiveInfinity)]);
        Assert.Equal([0.0, 1.0, 1.0], p.Keys.Select(k => k.Time));
        foreach (double t in new[] { double.NaN, double.NegativeInfinity, -1, 0, 0.5, 1, 2, double.PositiveInfinity })
            Assert.True(float.IsFinite(At(p, t)), $"t = {t}");
        Assert.Equal(0f, At(new KeyframeParam([new(double.NaN, 1f)]), 1));
    }

    [Fact]
    public void Keys_AreSortedWhenLoaded()
    {
        var options = EffectJson.Options;
        var loaded = (KeyframeParam)JsonSerializer.Deserialize<ParamValue>(
            """{"$type":"keyframe","Keys":[{"Time":2,"Value":5},{"Time":0,"Value":1}]}""", options)!;
        Assert.Equal([0.0, 2.0], loaded.Keys.Select(k => k.Time));
        Assert.Equal(3f, At(loaded, 1));

        var back = (KeyframeParam)JsonSerializer.Deserialize<ParamValue>(JsonSerializer.Serialize<ParamValue>(loaded, options), options)!;
        Assert.Equal(loaded.Keys, back.Keys);
        Assert.Equal([0.0], (loaded with { Keys = [new(9, 1f), new(0, 2f)] }).Keys.Take(1).Select(k => k.Time));
    }
}

public class BeatsBetweenTests
{
    private static readonly MusicAnalysis Song = new()
    {
        Duration = 10, Beats = [0.5, 1.0, 1.5, 2.0], Onsets = [0.25, 1.0, 1.75],
    };

    [Fact]
    public void BeatsBetween_IsHalfOpen_SoConsecutiveFramesNeverMissOrRepeatABeat()
    {
        Assert.Equal([1.0, 1.5], Song.BeatsBetween(0.5, 1.5));
        Assert.Equal([0.5], Song.BeatsBetween(0, 0.5));
        Assert.Empty(Song.BeatsBetween(1.0, 1.4));
        Assert.Empty(Song.BeatsBetween(2.0, 9));
        Assert.Empty(Song.BeatsBetween(1.5, 0.5));
        Assert.Empty(Song.BeatsBetween(double.NaN, 3));
        Assert.Equal([1.0, 1.75], Song.OnsetsBetween(0.25, 5));

        // Playback at about 15 fps with uneven frames: every beat turns up exactly once.
        var seen = new List<double>();
        var random = new Random(1);
        for (double t = 0, next; t < 3; t = next)
        {
            next = t + 0.05 + random.NextDouble() * 0.04;
            seen.AddRange(Song.BeatsBetween(t, next));
        }
        Assert.Equal(Song.Beats, seen);
    }

    [Fact]
    public void At_BeatFlag_IsMissedAt15Fps_WhichIsWhyBeatsBetweenExists()
    {
        // At() only flags a beat within one analysis frame (10 ms): frames 67 ms apart step over most beats.
        int flagged = Enumerable.Range(0, 45).Count(f => Song.At(f / 15.0 + 0.031).Beat);
        Assert.True(flagged < Song.Beats.Length);
    }
}
