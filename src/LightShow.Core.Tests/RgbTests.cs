using LightShow.Core;

namespace LightShow.Core.Tests;

public class RgbTests
{
    [Theory]
    [InlineData(0f, 1f, 0f, 0f)]
    [InlineData(1f / 3f, 0f, 1f, 0f)]
    [InlineData(2f / 3f, 0f, 0f, 1f)]
    public void Rgb_FromHsv_PrimaryHues(float h, float r, float g, float b)
    {
        var c = Rgb.FromHsv(h, 1f, 1f);
        Assert.Equal(r, c.R, 1e-4f);
        Assert.Equal(g, c.G, 1e-4f);
        Assert.Equal(b, c.B, 1e-4f);
    }

    [Fact]
    public void Rgb_Operators_Lerp_Clamp()
    {
        Assert.Equal(new Rgb(1.5f, 1f, 0.5f), new Rgb(1f, 0.5f, 0f) + new Rgb(0.5f, 0.5f, 0.5f));
        Assert.Equal(new Rgb(0.5f, 0.25f, 0f), new Rgb(1f, 0.5f, 0f) * 0.5f);
        Assert.Equal(new Rgb(0.25f, 0.25f, 0.25f), Rgb.Lerp(Rgb.Black, Rgb.White, 0.25f));
        Assert.Equal(new Rgb(1f, 0f, 0.5f), new Rgb(2f, -1f, 0.5f).Clamp01());
    }
}
