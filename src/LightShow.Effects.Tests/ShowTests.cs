using System.Numerics;
using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

/// <summary>Short-hands for building shows in tests.</summary>
internal static class Kit
{
    public static readonly Rgb Red = new(1, 0, 0), Green = new(0, 1, 0);

    /// <summary>31 LEDs of device "a" on a vertical line, 5 cm apart: y = 0 … 1.5 m.</summary>
    public static LedGeometry Line()
    {
        var inst = new Installation();
        for (int i = 0; i < 31; i++)
            inst.Leds.Add(new Led { Ref = new LedRef("a", i), Position = new Vector3(0, i * 0.05f, 0) });
        return LedGeometry.From(inst);
    }

    public static Clip Clip(Effect content, double start = 0, double duration = 100, string? id = null)
    {
        var clip = new Clip { Content = content, Start = start, Duration = duration };
        if (id != null) clip.Id = id;
        return clip;
    }

    public static Track Track(int priority, params Clip[] clips) => new() { Priority = priority, Clips = [.. clips] };
    public static Timeline Timeline(params Track[] tracks) => new() { Tracks = [.. tracks] };

    public static Solid Solid(Rgb color, float brightness = 1f)
    {
        var s = new Solid { Color = color };
        s.Params["brightness"] = new ConstantParam(brightness);
        return s;
    }

    public static T With<T>(this T effect, params (string Name, float Value)[] values) where T : Effect
    {
        foreach (var (name, value) in values) effect.Params[name] = new ConstantParam(value);
        return effect;
    }

    public static Rgb[] At(this ShowRenderer r, Timeline t, double time, LedGeometry g)
    {
        var o = new Rgb[g.Count];
        r.RenderTimeline(t, time, MusicFrame.Silent, o);
        return o;
    }

    /// <summary>Renders every frame from 0 to <paramref name="to"/> seconds and returns the last one.</summary>
    public static Rgb[] Play(this ShowRenderer r, Timeline t, double to, double fps, LedGeometry g)
    {
        Rgb[] last = [];
        for (int f = 0; f <= (int)Math.Round(to * fps); f++) last = r.At(t, f / fps, g);
        return last;
    }

    public static void AssertClose(Rgb[] expected, Rgb[] actual, float tolerance)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].R, actual[i].R, tolerance);
            Assert.Equal(expected[i].G, actual[i].G, tolerance);
            Assert.Equal(expected[i].B, actual[i].B, tolerance);
        }
    }
}

public class ShowTests
{
    private static readonly LedGeometry Line = Kit.Line();

    private static Timeline SparkleWithGravity() => Kit.Timeline(
        Kit.Track(0, Kit.Clip(new Sparkle { Color = Rgb.White }.With(("density", 0.5f)))),
        Kit.Track(1, Kit.Clip(new Gravity())));

    [Fact]
    public void Seek_MatchesStraightPlay()
    {
        var g = CatalogTests.Cone();
        var straight = new ShowRenderer(new Show(), g).Play(SparkleWithGravity(), 3, 30, g);
        Assert.Contains(straight, c => c.R > 0.1f);

        var t = SparkleWithGravity();
        var r = new ShowRenderer(new Show(), g);
        r.At(t, 0, g);
        Kit.AssertClose(straight, r.At(t, 3, g), 1e-4f); // forward jump
        r.At(t, 1, g);
        Kit.AssertClose(straight, r.At(t, 3, g), 1e-4f); // back and forward again
    }

    [Fact]
    public void Seek_GravityAddsSomethingToTheSparkle()
    {
        // Guards the test above against a Gravity that does nothing.
        var g = CatalogTests.Cone();
        var with = new ShowRenderer(new Show(), g).Play(SparkleWithGravity(), 3, 30, g);
        var t = SparkleWithGravity();
        t.Tracks.RemoveAt(1);
        var without = new ShowRenderer(new Show(), g).Play(t, 3, 30, g);
        Assert.Contains(Enumerable.Range(0, g.Count), i => MathF.Abs(with[i].R - without[i].R) > 0.05f);
    }

    /// <summary>A show with one group "g" (1 s long) that holds a single clip "c" with <paramref name="content"/>.</summary>
    private static Show ShowWithGroup(Effect content, double length = 1)
    {
        var show = new Show();
        show.Groups.Add(new GroupDefinition
        {
            Id = "g", Name = "Group", Length = length,
            Content = Kit.Timeline(Kit.Track(0, Kit.Clip(content, duration: length, id: "c"))),
            Exposed = [new ExposedParam("Brightness", "c", "brightness")],
        });
        return show;
    }

    private static GroupInstanceEffect Copy(GroupTimeMode mode = GroupTimeMode.Loop) => new() { DefinitionId = "g", TimeMode = mode };

    [Fact]
    public void Group_EditDefinition_UpdatesAllCopies()
    {
        var solid = Kit.Solid(Kit.Red);
        var show = ShowWithGroup(solid);
        var lower = Kit.Track(0, Kit.Clip(Copy()));
        lower.Mask = new HeightBandMask(0f, 0.5f);
        var upper = Kit.Track(1, Kit.Clip(Copy()));
        upper.Mask = new HeightBandMask(0.5f, 1f);
        var t = Kit.Timeline(lower, upper);
        var r = new ShowRenderer(show, Line);

        Assert.All(r.At(t, 0.2, Line), c => Assert.Equal(Kit.Red, c));
        solid.Color = Kit.Green;
        Assert.All(r.At(t, 0.3, Line), c => Assert.Equal(Kit.Green, c));
    }

    [Fact]
    public void Group_Override_ReplacesParam()
    {
        var show = ShowWithGroup(Kit.Solid(Kit.Red));
        var dimmed = Copy();
        dimmed.Overrides["Brightness"] = new ConstantParam(0.25f);
        var lower = Kit.Track(0, Kit.Clip(Copy()));
        lower.Mask = new HeightBandMask(0f, 0.45f);
        var upper = Kit.Track(1, Kit.Clip(dimmed));
        upper.Mask = new HeightBandMask(0.55f, 1f);

        var o = new ShowRenderer(show, Line).At(Kit.Timeline(lower, upper), 0.2, Line);
        Assert.Equal(1f, o[0].R, 1e-5f);       // plain copy keeps the definition's value
        Assert.Equal(0.25f, o[^1].R, 1e-5f);   // overridden copy
        Assert.IsType<ConstantParam>(show.Groups[0].Content.Tracks[0].Clips[0].Content.Params["brightness"]);
        Assert.Equal(new ConstantParam(1f), show.Groups[0].Content.Tracks[0].Clips[0].Content.Params["brightness"]);
    }

    [Fact]
    public void Group_TimeModes()
    {
        // The group fades red in over its 1 s length, so its color tells its local time.
        var solid = Kit.Solid(Kit.Red);
        solid.Params["brightness"] = new KeyframeParam([new(0, 0f), new(1, 1f)]);
        var show = ShowWithGroup(solid);
        var r = new ShowRenderer(show, Line);
        Rgb[] Render(GroupTimeMode mode, double time) =>
            r.At(Kit.Timeline(Kit.Track(0, Kit.Clip(Copy(mode), duration: 2.5))), time, Line);

        var definitionAtHalf = r.At(show.Groups[0].Content, 0.5, Line);
        Assert.Equal(0.5f, definitionAtHalf[0].R, 1e-5f);

        Kit.AssertClose(definitionAtHalf, Render(GroupTimeMode.Loop, 1.5), 1e-5f);
        Assert.All(Render(GroupTimeMode.Crop, 1.5), c => Assert.Equal(Rgb.Black, c));
        Kit.AssertClose(definitionAtHalf, Render(GroupTimeMode.Crop, 0.5), 1e-5f);
        Kit.AssertClose(definitionAtHalf, Render(GroupTimeMode.Stretch, 1.25), 1e-5f);
    }

    [Fact]
    public void Group_ContainingItself_RendersInsteadOfOverflowing()
    {
        var show = ShowWithGroup(Copy());
        var o = new ShowRenderer(show, Line).At(Kit.Timeline(Kit.Track(0, Kit.Clip(Copy()))), 0.2, Line);
        Assert.All(o, c => Assert.Equal(Rgb.Black, c));
    }

    [Fact]
    public void Group_WithModifier_KeepsStatePerCopy()
    {
        // Two copies of a "flash then trail" group, the second starting 0.5 s later: each must fade on its own clock.
        var show = new Show();
        show.Groups.Add(new GroupDefinition
        {
            Id = "g", Length = 5,
            Content = Kit.Timeline(
                Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White), duration: 0.1)),
                Kit.Track(1, Kit.Clip(new Trail().With(("decay", 0.25f)), duration: 5))),
        });
        var lower = Kit.Track(0, Kit.Clip(Copy(), start: 0, duration: 5));
        lower.Mask = new HeightBandMask(0f, 0.45f);
        var upper = Kit.Track(1, Kit.Clip(Copy(), start: 0.5, duration: 5));
        upper.Mask = new HeightBandMask(0.55f, 1f);

        var o = new ShowRenderer(show, Line).Play(Kit.Timeline(lower, upper), 1.1, 30, Line);
        Assert.Equal(0.25f, o[0].R, 0.03f);   // 1 s after its flash
        Assert.Equal(0.5f, o[^1].R, 0.03f);   // 0.5 s after its flash
    }

    [Fact]
    public void Group_DimOpaqueContent_ReplacesWhatIsBelow()
    {
        var grey = new Rgb(0.2f, 0.2f, 0.2f);
        var show = ShowWithGroup(Kit.Solid(grey));
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White))), Kit.Track(1, Kit.Clip(Copy())));
        Kit.AssertClose([.. Enumerable.Repeat(grey, Line.Count)], new ShowRenderer(show, Line).At(t, 0.2, Line), 1e-6f);
    }

    [Fact]
    public void Group_LeavesUnlitLedsTransparent()
    {
        static Sparkle Sparkle() => new Sparkle { Color = Kit.Green }.With(("density", 0.3f));
        var g = CatalogTests.Cone();
        var show = ShowWithGroup(Sparkle(), length: 5);
        Rgb[] Over(Effect top) => new ShowRenderer(show, g).At(
            Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Red))), Kit.Track(1, Kit.Clip(top))), 0.7, g);

        var grouped = Over(Copy());
        Assert.Contains(grouped, c => c == Kit.Red);     // unlit: what is below shows through
        Assert.Contains(grouped, c => c.G > 0.3f);       // lit
        Kit.AssertClose(Over(Sparkle()), grouped, 1e-5f); // grouping does not change the picture
    }

    [Fact]
    public void Group_AdditiveContent_KeepsItsLight()
    {
        var show = ShowWithGroup(Kit.Solid(Kit.Red, 0.5f));
        show.Groups[0].Content.Tracks[0].Blend = BlendMode.Add;
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Copy())));
        Assert.All(new ShowRenderer(show, Line).At(t, 0.2, Line), c => Assert.Equal(0.5f, c.R, 1e-5f));
    }

    [Fact]
    public void Detach_IsIndependent()
    {
        var solid = Kit.Solid(Kit.Red);
        var show = ShowWithGroup(solid);
        var kept = Copy();
        var detached = show.Detach(Copy());

        Assert.Equal(2, show.Groups.Count);
        Assert.NotEqual("g", detached.DefinitionId);
        Assert.Equal(detached.DefinitionId, show.Groups[1].Id);
        Assert.Equal("Group copy", show.Groups[1].Name);

        solid.Color = Kit.Green; // edit the original definition
        var r = new ShowRenderer(show, Line);
        Assert.All(r.At(Kit.Timeline(Kit.Track(0, Kit.Clip(kept))), 0.2, Line), c => Assert.Equal(Kit.Green, c));
        Assert.All(r.At(Kit.Timeline(Kit.Track(0, Kit.Clip(detached))), 0.2, Line), c => Assert.Equal(Kit.Red, c));
    }

    [Fact]
    public void ClipFade_RampsAlpha()
    {
        var clip = Kit.Clip(Kit.Solid(Rgb.White), start: 1, duration: 4);
        clip.FadeIn = 1;
        clip.FadeOut = 2;
        var t = Kit.Timeline(Kit.Track(0, clip));
        var r = new ShowRenderer(new Show(), Line);

        Assert.Equal(0f, r.At(t, 0.5, Line)[0].R);            // before the clip
        Assert.Equal(0.5f, r.At(t, 1.5, Line)[0].R, 1e-5f);   // half-way in
        Assert.Equal(1f, r.At(t, 2.5, Line)[0].R, 1e-5f);
        Assert.Equal(0.5f, r.At(t, 4, Line)[0].R, 1e-5f);     // half-way out
        Assert.Equal(0f, r.At(t, 5, Line)[0].R);              // after the clip
    }

    [Fact]
    public void Tracks_BlendByPriorityWithOpacityAndMask()
    {
        var top = Kit.Track(1, Kit.Clip(Kit.Solid(Kit.Green)));
        top.Opacity = 0.5f;
        top.Mask = new HeightBandMask(0.5f, 1f);
        var t = Kit.Timeline(top, Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Red))));
        var o = new ShowRenderer(new Show(), Line).At(t, 0, Line);
        Assert.Equal(Kit.Red, o[0]);
        Assert.Equal(new Rgb(0.5f, 0.5f, 0f), o[^1]);
    }

    [Fact]
    public void Scene_RendersItsLayers()
    {
        var scene = new Scene { Name = "Evening", Layers = [new Layer { Content = Kit.Solid(Kit.Red) }, new Layer { Content = new Trail(), Priority = 1 }] };
        var o = new Rgb[Line.Count];
        var r = new ShowRenderer(new Show(), Line);
        r.RenderScene(scene, 0, MusicFrame.Silent, o);
        r.RenderScene(scene, 3600, MusicFrame.Silent, o); // a long gap must not be simulated step by step
        Assert.All(o, c => Assert.Equal(Kit.Red, c));
    }

    [Fact]
    public void Show_JsonRoundTrip()
    {
        var show = ShowWithGroup(Kit.Solid(Kit.Red));
        show.Palettes.Add(new Palette("Mine", [Kit.Red, Kit.Green]));
        var copy = Copy(GroupTimeMode.Stretch);
        copy.Overrides["Brightness"] = new KeyframeParam([new(0, 0.2f), new(1, 0.8f)]);
        var track = Kit.Track(2, Kit.Clip(copy, start: 1, duration: 3), Kit.Clip(new Gravity(), start: 4, duration: 2));
        track.Name = "Main";
        track.Blend = BlendMode.Add;
        track.Opacity = 0.7f;
        track.Mask = new ChainRangeMask("a", 3, 20);
        track.Clips[0].FadeIn = 0.5;
        track.Clips[0].FadeOut = 0.25;
        show.Timelines.Add(new Timeline { Name = "Song", Length = 10, MusicPath = "song.mp3", MusicHash = "abc", Tracks = [track] });
        show.Scenes.Add(new Scene
        {
            Name = "Evening",
            Layers = [new Layer { Content = new Fire(), Mask = new SphereMask(new Vector3(0.5f), 0.4f), Opacity = 0.5f, Priority = 3 }],
        });

        string path = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "old content that must be replaced");
            ShowStore.Save(show, path);
            Assert.Contains("\"Version\": 1", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
            var back = ShowStore.Load(path);

            Assert.Equal(JsonSerializer.Serialize(show, EffectJson.Options), JsonSerializer.Serialize(back, EffectJson.Options));
            var clip = back.Timelines[0].Tracks[0].Clips[0];
            var loaded = Assert.IsType<GroupInstanceEffect>(clip.Content);
            Assert.Equal(GroupTimeMode.Stretch, loaded.TimeMode);
            Assert.Equal(copy.Overrides["Brightness"].Eval(null!, 0.5), loaded.Overrides["Brightness"].Eval(null!, 0.5));
            Assert.Equal(track.Clips[0].Id, clip.Id);
            Assert.Equal(new ChainRangeMask("a", 3, 20), back.Timelines[0].Tracks[0].Mask);
            Assert.IsType<Fire>(back.Scenes[0].Layers[0].Content);
            Assert.Equal(show.Groups[0].Exposed, back.Groups[0].Exposed);
            Assert.Equal(show.Palettes[0].Stops, back.Palettes[0].Stops);

            Kit.AssertClose(new ShowRenderer(show, Line).At(show.Timelines[0], 2, Line),
                new ShowRenderer(back, Line).At(back.Timelines[0], 2, Line), 0f);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Two devices: "a" with 30 LEDs and "b" with 20, stacked on one vertical line.</summary>
    private static Installation TwoDevices()
    {
        var inst = Installation.CreateUnscanned([
            new DeviceInfo("a", "virtual", "", "A", 30, ColorFormat.Rgb),
            new DeviceInfo("b", "virtual", "", "B", 20, ColorFormat.Rgb)]);
        for (int i = 0; i < inst.Leds.Count; i++) inst.Leds[i].Position = new Vector3(0, i * 0.03f, 0);
        return inst;
    }

    [Fact]
    public void Baker_SameFrameCountPerDevice()
    {
        var inst = TwoDevices();
        // Red on device a only, fading in over the first second.
        var red = Kit.Solid(Kit.Red);
        red.Params["brightness"] = new KeyframeParam([new(0, 0f), new(1, 1f)]);
        var track = Kit.Track(0, Kit.Clip(red));
        track.Mask = new ChainRangeMask("a", 0, 29);
        var r = new ShowRenderer(new Show(), LedGeometry.From(inst));

        var baked = Baker.Render(r, Kit.Timeline(track), 0, 2, 15, inst, 3382);

        Assert.Equal(["a", "b"], baked.Keys.Order());
        Assert.Equal(30, baked["a"].Count);
        Assert.Equal(30, baked["b"].Count);
        Assert.All(baked["a"], f => Assert.Equal(30, f.Length));
        Assert.All(baked["b"], f => Assert.Equal(20, f.Length));
        Assert.Equal(0f, baked["a"][0][29].R);
        Assert.Equal(7 / 15f, baked["a"][7][29].R, 1e-4f);
        Assert.Equal(1f, baked["a"][29][0].R);
        Assert.All(baked["b"], f => Assert.All(f, c => Assert.Equal(Rgb.Black, c)));
    }

    [Fact]
    public void Baker_RendersWithoutMusic()
    {
        var inst = TwoDevices();
        var r = new ShowRenderer(new Show(), LedGeometry.From(inst)) { MusicAt = _ => MusicFrame.Silent with { Level = 1f } };
        var loud = Kit.Solid(Rgb.White);
        loud.Params["brightness"] = new MusicParam(MusicInput.Level, 0f, 1f);

        var baked = Baker.Render(r, Kit.Timeline(Kit.Track(0, Kit.Clip(loud))), 0, 1, 15, inst, 3382);

        Assert.All(baked["a"], f => Assert.All(f, c => Assert.Equal(Rgb.Black, c)));
        Assert.NotNull(r.MusicAt); // handed back as it was
    }

    [Fact]
    public void Baker_LowFrameRate_MatchesPlayback()
    {
        var inst = TwoDevices();
        var g = LedGeometry.From(inst);
        static Timeline FlashWithTrail() => Kit.Timeline(
            Kit.Track(0, Kit.Clip(Kit.Solid(Rgb.White), duration: 0.3)),
            Kit.Track(1, Kit.Clip(new Trail().With(("decay", 0.5f)))));

        var baked = Baker.Render(new ShowRenderer(new Show(), g), FlashWithTrail(), 0, 4, 1, inst, 3382);

        var played = new ShowRenderer(new Show(), g).Play(FlashWithTrail(), 3, 60, g);
        Assert.Equal(4, baked["a"].Count);
        Assert.InRange(played[0].R, 0.1f, 0.2f); // 0.5 ^ 2.7 s
        Assert.Equal(played[0], baked["a"][3][0]);
        Assert.Equal(played[49], baked["b"][3][19]);
    }

    [Fact]
    public void Baker_RejectsARendererForAnotherInstallation()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            Baker.Render(new ShowRenderer(new Show(), Line), Kit.Timeline(), 0, 1, 15, TwoDevices(), 3382));
        Assert.Contains("31", ex.Message);
        Assert.Contains("50", ex.Message);
    }

    [Fact]
    public void Store_LoadsFilesWithoutVersion()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lightshow-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ \"Scenes\": [ { \"Name\": \"Old\" } ] }");
            var show = ShowStore.Load(path);
            Assert.Equal(1, show.Version);
            Assert.Equal("Old", show.Scenes[0].Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Baker_ThrowsOverCapacity()
    {
        var inst = TwoDevices();
        var r = new ShowRenderer(new Show(), LedGeometry.From(inst));
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Kit.Solid(Kit.Red), duration: 1000)));

        Assert.Equal(3382, Baker.Render(r, t, 0, 3382 / 15.0, 15, inst, 3382)["a"].Count);
        var ex = Assert.Throws<InvalidOperationException>(() => Baker.Render(r, t, 0, 3383 / 15.0, 15, inst, 3382));
        Assert.Contains("3383", ex.Message);
    }
}
