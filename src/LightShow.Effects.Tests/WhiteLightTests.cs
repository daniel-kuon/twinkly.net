using System.Text.Json;
using LightShow.Core;

namespace LightShow.Effects.Tests;

public class WhiteLightTests
{
    private static readonly Rgb Orange = new(0.5f, 0.25f, 0f);
    private const float Luminance = 0.5f; // the brightest channel

    private static Rgb[] Compose(Layer layer)
    {
        var c = new EffectContext { Geometry = CatalogTests.Cone() };
        var output = new Rgb[c.Geometry.Count];
        Compositor.Compose([(layer, 0.0)], c, output);
        return output;
    }

    [Fact]
    public void AWhiteLayer_KeepsItsBrightnessAndLosesItsColor()
    {
        var colored = Compose(new Layer { Content = new Solid { Color = Orange } });
        Assert.Equal(Orange, colored[0]);

        var white = Compose(new Layer { Content = new Solid { Color = Orange }, WhiteLight = true });
        Assert.All(white, px =>
        {
            Assert.Equal(Luminance, px.R, 1e-5f);
            Assert.Equal(px.R, px.G);
            Assert.Equal(px.R, px.B);
        });

        // RGB devices get three equal bytes, RGBW devices only the white one (W,R,G,B), AWW no amber.
        byte level = (byte)MathF.Round(Luminance * 255);
        var bytes = new byte[4];
        ColorEncoder.Encode(white.AsSpan(0, 1), ColorFormat.Rgb, bytes);
        Assert.Equal(new byte[] { level, level, level, 0 }, bytes);
        ColorEncoder.Encode(white.AsSpan(0, 1), ColorFormat.Rgbw, bytes);
        Assert.Equal(new byte[] { level, 0, 0, 0 }, bytes);
        ColorEncoder.Encode(colored.AsSpan(0, 1), ColorFormat.Rgbw, bytes);
        Assert.Equal(new byte[] { 0, 128, 64, 0 }, bytes);
        var aww = new byte[3];
        ColorEncoder.Encode(white.AsSpan(0, 1), ColorFormat.Aww, aww);
        var order = ColorEncoder.AwwOrder.ToArray();
        Assert.Equal(0, aww[Array.IndexOf(order, AwwChannel.Amber)]);
        Assert.True(aww[Array.IndexOf(order, AwwChannel.Warm)] > 0 && aww[Array.IndexOf(order, AwwChannel.Cold)] > 0);
    }

    [Fact]
    public void OnlyTheWhiteLayerIsConverted_AndATrackHandsTheOptionToItsClips()
    {
        var c = new EffectContext { Geometry = CatalogTests.Cone() };
        var output = new Rgb[c.Geometry.Count];
        Compositor.Compose(
        [
            (new Layer { Content = new Solid { Color = new Rgb(0f, 0f, 1f) } }, 0.0),
            (new Layer { Content = new Solid { Color = new Rgb(0.25f, 0f, 0f) }, WhiteLight = true, Blend = BlendMode.Add, Priority = 1 }, 0.0),
        ], c, output);
        Assert.Equal(0.25f, output[0].R, 1e-5f);
        Assert.Equal(0.25f, output[0].G, 1e-5f);
        Assert.Equal(1f, output[0].B, 1e-5f);

        var timeline = new Timeline
        {
            Length = 2,
            Tracks = [new Track { WhiteLight = true, Clips = [new Clip { Duration = 2, Content = new Solid { Color = Orange } }] }],
        };
        new ShowRenderer(new Show(), c.Geometry).RenderTimeline(timeline, 1, MusicFrame.Silent, output);
        Assert.Equal(new Rgb(Luminance, Luminance, Luminance), output[0]);
    }

    [Fact]
    public void ShowsSavedBeforeTheOption_LoadWithItOff_AndItSurvivesSaving()
    {
        EffectRegistry.EnsureRegistered();
        var options = EffectJson.Options;
        var layer = JsonSerializer.Deserialize<Layer>("""{"Content":{"$type":"solid","Params":{}},"Opacity":1,"Enabled":true}""", options)!;
        Assert.False(layer.WhiteLight);
        Assert.False(JsonSerializer.Deserialize<Track>("""{"Name":"a","Clips":[]}""", options)!.WhiteLight);

        layer.WhiteLight = true;
        Assert.True(JsonSerializer.Deserialize<Layer>(JsonSerializer.Serialize(layer, options), options)!.WhiteLight);
        Assert.True(JsonSerializer.Deserialize<Track>(JsonSerializer.Serialize(new Track { WhiteLight = true }, options), options)!.WhiteLight);
    }

    [Fact]
    public void EveryEffectInTheList_SaysWhatItLooksLike()
    {
        Assert.All(EffectRegistry.All, info =>
        {
            Assert.InRange(info.Description.Length, 15, 90);
            Assert.EndsWith(".", info.Description);
        });
        Assert.Equal(EffectRegistry.All.Count, EffectRegistry.All.Select(i => i.Description).Distinct().Count());
    }
}
