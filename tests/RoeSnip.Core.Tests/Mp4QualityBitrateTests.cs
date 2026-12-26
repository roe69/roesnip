using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

public class Mp4QualityBitrateTests
{
    [Fact]
    public void Estimate_Quality20_IsTheTierBitrate_AndSixStepsHalveIt()
    {
        Assert.Equal(8_000_000, Mp4QualityBitrate.Estimate(20, 8_000_000));
        Assert.Equal(4_000_000, Mp4QualityBitrate.Estimate(26, 8_000_000));
        Assert.Equal(16_000_000, Mp4QualityBitrate.Estimate(14, 8_000_000));
    }

    [Fact]
    public void Estimate_IsClamped()
    {
        Assert.Equal(500_000, Mp4QualityBitrate.Estimate(51, 1_000_000));
        Assert.Equal(800_000_000, Mp4QualityBitrate.Estimate(1, 150_000_000));
    }

    [Fact]
    public void MediaFoundationQuality_IsInverse_1To100_51To0()
    {
        Assert.Equal(100, Mp4QualityBitrate.ToMediaFoundationQuality(1));
        Assert.Equal(0, Mp4QualityBitrate.ToMediaFoundationQuality(51));
        Assert.Equal(62, Mp4QualityBitrate.ToMediaFoundationQuality(20));
        Assert.Equal(100, Mp4QualityBitrate.ToMediaFoundationQuality(-5));
        Assert.Equal(0, Mp4QualityBitrate.ToMediaFoundationQuality(99));
    }

    [Theory]
    [InlineData(64, 12000)]
    [InlineData(128, 16000)]
    [InlineData(160, 20000)]
    [InlineData(192, 24000)]
    [InlineData(320, 24000)]
    public void NearestMfAac_PicksAValidValue(int kbps, int expectedBytes)
    {
        Assert.Equal(expectedBytes, Mp4QualityBitrate.NearestMfAacBytesPerSecond(kbps));
    }
}
