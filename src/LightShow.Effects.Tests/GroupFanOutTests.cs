using System.Diagnostics;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class GroupFanOutTests
{
    private static readonly LedGeometry Line = Kit.Line();

    private static GroupInstanceEffect Copy(string id) => new() { DefinitionId = id };

    private static GroupDefinition Group(string id, params Effect[] contents) => new()
    {
        Id = id, Name = id, Length = 10,
        Content = Kit.Timeline([.. contents.Select((e, i) => Kit.Track(i, Kit.Clip(e, duration: 10)))]),
    };

    private static void WarmUp()
    {
        var show = new Show { Groups = { Group("w", Kit.Solid(Kit.Red)) } };
        new ShowRenderer(show, Line).At(Kit.Timeline(Kit.Track(0, Kit.Clip(Copy("w")))), 0.1, Line);
    }

    [Fact]
    public void Group_WithSixCopiesOfItself_RendersQuicklyAndWarns()
    {
        WarmUp();
        var show = new Show();
        show.Groups.Add(Group("g", [Kit.Solid(Kit.Red), .. Enumerable.Range(0, 6).Select(_ => Copy("g"))]));
        var r = new ShowRenderer(show, Line);
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Copy("g"))));

        var watch = Stopwatch.StartNew();
        var o = r.At(t, 0.2, Line);
        watch.Stop();

        Assert.All(o, c => Assert.Equal(Kit.Red, c)); // the group's own content still draws; the copies of itself do not
        Assert.Contains(r.Warnings, w => w.Contains("contains itself"));
        Assert.True(watch.ElapsedMilliseconds < 50, $"Frame took {watch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void Groups_ContainingEachOther_DrawNothingInside()
    {
        var show = new Show { Groups = { Group("a", Kit.Solid(Kit.Green), Copy("b")), Group("b", Copy("a")) } };
        var r = new ShowRenderer(show, Line);
        var o = r.At(Kit.Timeline(Kit.Track(0, Kit.Clip(Copy("a")))), 0.2, Line);
        Assert.All(o, c => Assert.Equal(Kit.Green, c));
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void GroupChain_EightDeepTenCopiesEach_StaysBounded()
    {
        WarmUp();
        // g0 holds 10 copies of g1, … g7 holds red: 10^8 copies if every one were played.
        var show = new Show();
        for (int i = 0; i < 7; i++)
            show.Groups.Add(Group($"g{i}", [.. Enumerable.Range(0, 10).Select(_ => Copy($"g{i + 1}"))]));
        show.Groups.Add(Group("g7", Kit.Solid(Kit.Red)));
        var r = new ShowRenderer(show, Line);
        var t = Kit.Timeline(Kit.Track(0, Kit.Clip(Copy("g0"))));

        var watch = Stopwatch.StartNew();
        var first = r.At(t, 0.2, Line);
        long firstMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var second = r.At(t, 0.25, Line);
        long secondMs = watch.ElapsedMilliseconds;

        Assert.All(first, c => Assert.Equal(Kit.Red, c));
        Assert.Equal(first, second); // the same copies get to play every frame
        Assert.Contains(r.Warnings, w => w.Contains("256"));
        Assert.True(firstMs < 1000 && secondMs < 50, $"Frames took {firstMs} and {secondMs} ms.");
    }

    [Fact]
    public void Warnings_AreEmptyForAnOrdinaryShow()
    {
        var show = new Show { Groups = { Group("a", Kit.Solid(Kit.Green)) } };
        var r = new ShowRenderer(show, Line);
        r.At(Kit.Timeline(Kit.Track(0, Kit.Clip(Copy("a"))), Kit.Track(1, Kit.Clip(Copy("a")))), 0.2, Line);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void GroupBudget_IsNotUsedUpByReplaySteps()
    {
        // 3 copies of a looping group under a trail: a seek replays hundreds of steps, each rendering every copy.
        var show = new Show { Groups = { Group("a", Kit.Solid(Kit.Green)) } };
        show.Groups[0].Length = 0.1;
        var t = Kit.Timeline(
            Kit.Track(0, Kit.Clip(Copy("a"))), Kit.Track(1, Kit.Clip(Copy("a"))), Kit.Track(2, Kit.Clip(Copy("a"))),
            Kit.Track(3, Kit.Clip(new Trail())));
        var r = new ShowRenderer(show, Line);
        r.At(t, 0, Line);
        var o = r.At(t, 50, Line);
        Assert.All(o, c => Assert.Equal(Kit.Green, c));
        Assert.Empty(r.Warnings);
    }
}

public class ShowPaletteTests
{
    private static readonly LedGeometry Line = Kit.Line();

    private static Rgb[] Render(Show show, string paletteName) =>
        new ShowRenderer(show, Line).At(Kit.Timeline(Kit.Track(0, Kit.Clip(new HeightGradient { PaletteName = paletteName }))), 0.1, Line);

    [Fact]
    public void PaletteEffect_UsesThePaletteOfTheShow()
    {
        var show = new Show { Palettes = { new Palette("Mine", [Kit.Green, Kit.Green]) } };
        Assert.All(Render(show, "Mine"), c => Assert.Equal(Kit.Green, c));
    }

    [Fact]
    public void PaletteEffect_ShowPaletteWinsOverABuiltInOfTheSameName()
    {
        var show = new Show { Palettes = { new Palette("Fire", [Kit.Green, Kit.Green]) } };
        Assert.All(Render(show, "Fire"), c => Assert.Equal(Kit.Green, c));
    }

    [Fact]
    public void PaletteEffect_WithoutAName_UsesTheFirstBuiltIn()
    {
        Assert.Equal(Render(new Show(), Palette.BuiltIn[0].Name), Render(new Show(), null!));

        // A file from elsewhere may say "null" for the name.
        string json = ShowStore.ToJson(new Show
        {
            Scenes = { new Scene { Layers = { new Layer { Content = new HeightGradient { PaletteName = "to be null" } } } } },
        }).Replace("\"to be null\"", "null");
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, json);
            Assert.Equal("", ((PaletteEffect)ShowStore.Load(path).Scenes[0].Layers[0].Content).PaletteName);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PaletteEffect_FallsBackToBuiltIn()
    {
        var show = new Show { Palettes = { new Palette("Mine", [Kit.Green, Kit.Green]) } };
        Assert.Equal(Render(new Show(), "Ice"), Render(show, "Ice"));
        Assert.Equal(Render(new Show(), "Rainbow"), Render(show, "No such palette"));
        Assert.NotEqual(Render(new Show(), "Ice"), Render(new Show(), "Rainbow"));
    }
}
