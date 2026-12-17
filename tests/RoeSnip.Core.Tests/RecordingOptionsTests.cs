using RoeSnip.Core.Recording;
using RoeSnip.Core.Recording.Gif;
using RoeSnip.Core.Settings;
using Xunit;

namespace RoeSnip.Core.Tests;

/// <summary>Settings -> RecordingOptions parsing/clamping, output scaling and the GIF option
/// mapping (RecordingOptions.ApplyToGif).</summary>
public class RecordingOptionsTests
{
    [Fact]
    public void FromSettings_Defaults_AreTheNeutralOptions()
    {
        var o = RecordingOptions.FromSettings(new RoeSnipSettings());
        Assert.Equal(RecordingOptions.Default, o);
    }

    [Fact]
    public void FromSettings_ParsesEnumNames_CaseInsensitive()
    {
        var o = RecordingOptions.FromSettings(new RoeSnipSettings
        {
            RecRateControl = "constantquality",
            RecEncoder = "Hardware",
            RecGifDither = "SierraLite",
        });
        Assert.Equal(Mp4RateControl.ConstantQuality, o.RateControl);
        Assert.Equal(Mp4EncoderChoice.Hardware, o.Encoder);
        Assert.Equal(RoeSnip.Core.Recording.Gif.GifDitherMode.SierraLite, o.GifDither);
    }

    [Fact]
    public void FromSettings_UnknownOrNumericEnums_FallBackToAuto()
    {
        var o = RecordingOptions.FromSettings(new RoeSnipSettings
        {
            RecRateControl = "Turbo",
            RecEncoder = "99",
            RecGifDither = "",
        });
        Assert.Equal(Mp4RateControl.Auto, o.RateControl);
        Assert.Equal(Mp4EncoderChoice.Auto, o.Encoder);
        Assert.Null(o.GifDither);
    }

    [Fact]
    public void FromSettings_ClampsEveryNumber()
    {
        var o = RecordingOptions.FromSettings(new RoeSnipSettings
        {
            RecQuality = 99,
            RecBitrateKbps = 1,
            RecKeyframeSeconds = double.NaN,
            RecAudioBitrateKbps = 9999,
            RecScalePercent = 3,
            RecCountdownSeconds = -4,
            RecMaxDurationSeconds = int.MaxValue,
            RecGifColors = 1000,
            RecGifDitherStrength = 500,
            RecGifLoopCount = -1,
        });
        Assert.Equal(51, o.Quality);
        Assert.Equal(250, o.BitrateKbps);
        Assert.Equal(2.0, o.KeyframeSeconds);
        Assert.Equal(320, o.AudioBitrateKbps);
        Assert.Equal(10, o.ScalePercent);
        Assert.Equal(0, o.CountdownSeconds);
        Assert.Equal(24 * 3600, o.MaxDurationSeconds);
        Assert.Equal(256, o.GifColors);
        Assert.Equal(100, o.GifDitherStrength);
        Assert.Equal(0, o.GifLoopCount);
    }

    [Theory]
    [InlineData(1920, 1080, 100, 1920, 1080)]
    [InlineData(1921, 1081, 100, 1920, 1080)]
    [InlineData(1920, 1080, 50, 960, 540)]
    [InlineData(1001, 501, 33, 330, 164)]
    [InlineData(8, 4, 10, 2, 2)]
    public void ScaledSize_IsEvenAndNeverBelowTwo(int w, int h, int pct, int ew, int eh)
    {
        var (sw, sh) = new RecordingOptions { ScalePercent = pct }.ScaledSize(w, h);
        Assert.Equal((ew, eh), (sw, sh));
    }

    [Fact]
    public void ApplyToGif_Auto_KeepsTheTierAndOnlySetsLoop()
    {
        var tier = GifSizePresets.ForPreset(GifSizePreset.Compact);
        var o = new RecordingOptions { GifLoopCount = 3 }.ApplyToGif(tier);
        Assert.Equal(tier with { LoopCount = 3 }, o);
    }

    [Fact]
    public void ApplyToGif_ExplicitValues_OverrideTheTier()
    {
        var tier = GifSizePresets.ForPreset(GifSizePreset.Quality);
        var o = new RecordingOptions
        {
            GifColors = 64,
            GifDither = RoeSnip.Core.Recording.Gif.GifDitherMode.FloydSteinberg,
            GifDitherStrength = 40,
        }.ApplyToGif(tier);
        Assert.Equal(64, o.MaxPaletteColors);
        Assert.Equal(RoeSnip.Core.Recording.Gif.GifDitherMode.FloydSteinberg, o.DitherMode);
        Assert.Equal(0.4, o.DitherStrength, 3);
        Assert.Equal(tier.ChannelTolerance, o.ChannelTolerance);
    }

    [Fact]
    public void ApplyToGif_256Colours_CapsAtTheFormatCeiling()
    {
        var o = new RecordingOptions { GifColors = 256 }.ApplyToGif(new GifEncoderOptions());
        Assert.Equal(255, o.MaxPaletteColors);
    }

    [Fact]
    public void Json_RoundTripsAndClamps()
    {
        var req = System.Text.Json.Nodes.JsonNode.Parse(
            "{\"cmd\":\"recopts\",\"rateControl\":\"Bitrate\",\"bitrateKbps\":8000,\"scalePercent\":500,\"gifDither\":\"Auto\",\"showCursor\":false}")!
            .AsObject();
        Assert.Null(RecordingOptionsJson.Apply(req, new RecordingOptions { GifDither = RoeSnip.Core.Recording.Gif.GifDitherMode.None }, out var o));
        Assert.Equal(Mp4RateControl.Bitrate, o.RateControl);
        Assert.Equal(8000, o.BitrateKbps);
        Assert.Equal(100, o.ScalePercent);
        Assert.Null(o.GifDither);
        Assert.False(o.ShowCursor);
        Assert.Equal("Bitrate", RecordingOptionsJson.ToJson(o)["rateControl"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("{\"cmd\":\"recopts\",\"rateControl\":\"Turbo\"}")]
    [InlineData("{\"cmd\":\"recopts\",\"quality\":1.5}")]
    [InlineData("{\"cmd\":\"recopts\",\"nope\":1}")]
    public void Json_RejectsBadFields(string json)
    {
        var req = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        Assert.NotNull(RecordingOptionsJson.Apply(req, RecordingOptions.Default, out _));
    }

    [Fact]
    public void Estimate_BitrateMode_UsesTheChosenRates_AndScaleShrinksTheTier()
    {
        var bitrate = new RecordingOptions { RateControl = Mp4RateControl.Bitrate, BitrateKbps = 8000, AudioBitrateKbps = 128 };
        Assert.Equal(1_000_000 + 16_000,
            RecordingSizeEstimator.Mp4BytesPerSecond(1920, 1080, 30, GifSizePreset.Quality, true, bitrate));
        var half = new RecordingOptions { ScalePercent = 50 };
        Assert.Equal(RecordingSizeEstimator.Mp4BytesPerSecond(960, 540, 30, GifSizePreset.Quality, false),
            RecordingSizeEstimator.Mp4BytesPerSecond(1920, 1080, 30, GifSizePreset.Quality, false, half));
    }
}
