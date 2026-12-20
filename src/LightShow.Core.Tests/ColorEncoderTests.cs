using LightShow.Core;

namespace LightShow.Core.Tests;

public class ColorEncoderTests
{
    private static byte[] Encode(ColorFormat f, params Rgb[] src)
    {
        var dst = new byte[src.Length * ColorEncoder.BytesPerLed(f)];
        ColorEncoder.Encode(src, f, dst);
        return dst;
    }

    // Reads AWW bytes by channel so the test survives a corrected AwwOrder.
    private static (int Amber, int Warm, int Cold) Aww(Rgb c)
    {
        var b = Encode(ColorFormat.Aww, c);
        var order = ColorEncoder.AwwOrder;
        return (b[order.IndexOf(AwwChannel.Amber)], b[order.IndexOf(AwwChannel.Warm)], b[order.IndexOf(AwwChannel.Cold)]);
    }

    [Fact]
    public void BytesPerLed_PerFormat()
    {
        Assert.Equal(3, ColorEncoder.BytesPerLed(ColorFormat.Rgb));
        Assert.Equal(4, ColorEncoder.BytesPerLed(ColorFormat.Rgbw));
        Assert.Equal(3, ColorEncoder.BytesPerLed(ColorFormat.Aww));
    }

    [Fact]
    public void Encode_Rgb_ScalesTo255() =>
        Assert.Equal(new byte[] { 255, 128, 0 }, Encode(ColorFormat.Rgb, new Rgb(1f, 0.5f, 0f)));

    [Fact]
    public void Encode_Rgb_ClampsOutOfRange() =>
        Assert.Equal(new byte[] { 255, 0, 255 }, Encode(ColorFormat.Rgb, new Rgb(2f, -1f, 1f)));

    [Fact]
    public void Encode_Rgbw_ExtractsWhite()
    {
        // order W,R,G,B
        Assert.Equal(new byte[] { 255, 0, 0, 0, 0, 255, 0, 0 },
            Encode(ColorFormat.Rgbw, Rgb.White, new Rgb(1f, 0f, 0f)));
    }

    [Fact]
    public void Encode_Aww()
    {
        var white = Aww(Rgb.White);
        Assert.Equal(0, white.Amber);
        Assert.True(white.Warm > 0 && white.Cold > 0);

        var orange = Aww(new Rgb(1f, 0.4f, 0f));
        Assert.True(orange.Amber > orange.Warm && orange.Amber > orange.Cold);
        Assert.Equal(0, orange.Cold);

        var blue = Aww(new Rgb(0f, 0f, 1f));
        Assert.True(blue.Cold > blue.Warm && blue.Cold > blue.Amber);
        Assert.Equal(0, blue.Amber);

        Assert.Equal((0, 0, 0), Aww(Rgb.Black));

        var gray = Aww(new Rgb(0.5f, 0.5f, 0.5f));
        double ratio = (double)(gray.Amber + gray.Warm + gray.Cold) / (white.Amber + white.Warm + white.Cold);
        Assert.InRange(ratio, 0.4, 0.6);
    }

    [Fact]
    public void Encode_Aww_GreenIsNotDark()
    {
        var green = Aww(new Rgb(0f, 1f, 0f));
        Assert.True(green.Warm > 60, $"warm {green.Warm}");
        Assert.Equal((0, 0), (green.Amber, green.Cold));
        Assert.True(Aww(new Rgb(0f, 0.5f, 0f)).Warm < green.Warm);

        // The green of a palette color adds to it, without washing out what the color is mostly made of.
        var yellow = Aww(new Rgb(1f, 1f, 0f));
        Assert.True(yellow.Amber > yellow.Warm && yellow.Warm > 0);
        var cyan = Aww(new Rgb(0f, 1f, 1f));
        Assert.True(cyan.Cold > cyan.Warm && cyan.Warm > 0);
    }

    [Fact]
    public void Encode_Aww_DefaultOrderIsAmberWarmCold() =>
        Assert.Equal(new[] { AwwChannel.Amber, AwwChannel.Warm, AwwChannel.Cold }, ColorEncoder.AwwOrder.ToArray());

    [Fact]
    public void Encode_ThrowsWhenDestinationTooSmall() =>
        Assert.Throws<ArgumentException>(() => ColorEncoder.Encode(new Rgb[2], ColorFormat.Rgb, new byte[5]));

    [Fact]
    public void Encode_TreatsNaNAsZero()
    {
        Assert.Equal(new byte[] { 0, 255, 0 }, Encode(ColorFormat.Rgb, new Rgb(float.NaN, 1f, float.NaN)));
        // A NaN channel must not poison the others through the shared white component.
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, Encode(ColorFormat.Rgbw, new Rgb(float.NaN, 1f, 1f)));
    }
}
