using RoeSnip.Core.Color;
using Xunit;

namespace RoeSnip.Core.Tests;

public class HsvToRgbTests
{
    [Theory]
    [InlineData(0, 1, 1, 255, 0, 0)]
    [InlineData(120, 1, 1, 0, 255, 0)]
    [InlineData(240, 1, 1, 0, 0, 255)]
    [InlineData(60, 1, 1, 255, 255, 0)]
    [InlineData(360, 1, 1, 255, 0, 0)]
    [InlineData(-120, 1, 1, 0, 0, 255)]
    [InlineData(0, 0, 1, 255, 255, 255)]
    [InlineData(200, 0.5, 0, 0, 0, 0)]
    [InlineData(30, 2, 1, 255, 128, 0)]
    public void KnownColors(double h, double s, double v, int r, int g, int b) =>
        Assert.Equal(((byte)r, (byte)g, (byte)b), ColorFormatting.HsvToRgb(h, s, v));

    [Fact]
    public void RoundTripsEveryChannelStep()
    {
        for (int r = 0; r < 256; r += 15)
        for (int g = 0; g < 256; g += 15)
        for (int b = 0; b < 256; b += 15)
        {
            var (h, s, v) = ColorFormatting.RgbToHsv((byte)r, (byte)g, (byte)b);
            Assert.Equal(((byte)r, (byte)g, (byte)b), ColorFormatting.HsvToRgb(h, s, v));
        }
    }
}
