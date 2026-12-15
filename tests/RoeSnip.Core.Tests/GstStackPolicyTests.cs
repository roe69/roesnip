using RoeSnip.Core.Recording;
using Xunit;

namespace RoeSnip.Core.Tests;

public class GstStackPolicyTests
{
    // gstreamer1.0-plugins-base/-good/-bad + pulseaudio, no -ugly, no libav: a stock Ubuntu desktop.
    private static readonly HashSet<string> StockUbuntu = new()
    {
        "coreelements", "app", "videoconvertscale", "audioconvert", "audioresample", "audiomixer",
        "videotestsrc", "audiotestsrc", "isomp4", "pulseaudio", "videoparsersbad", "opus", "va", "nvcodec",
    };

    [Fact]
    public void StockDesktop_LacksSoftwareH264AndAac()
    {
        var missing = GstStackPolicy.MissingFromSystem(StockUbuntu.Contains);
        Assert.Equal(new[] { "software H.264 encoder", "AAC encoder" }, missing);
    }

    [Fact]
    public void X264AndLibav_Complete_OldVideoconvertNameCounts()
    {
        var plugins = new HashSet<string>(StockUbuntu) { "x264", "libav" };
        plugins.Remove("videoconvertscale");
        plugins.Add("videoconvert");
        Assert.Empty(GstStackPolicy.MissingFromSystem(plugins.Contains));
    }

    [Theory]
    [InlineData("libgstreamer-1.0.so.0.2402.0", 24)]
    [InlineData("libgstreamer-1.0.so.0.2810.0", 28)]
    [InlineData("libgstreamer-1.0.so.0.1604.0", 16)]
    [InlineData("libgstreamer-1.0.so.0", null)]
    [InlineData("libgstreamer-1.0.so.0.abc", null)]
    public void MinorFromFileName(string name, int? minor) =>
        Assert.Equal(minor, GstStackPolicy.MinorFromFileName(name));

    [Theory]
    [InlineData(null, true, null, GstStackPolicy.Stack.System)]
    [InlineData(null, true, "lacks AAC encoder", GstStackPolicy.Stack.Bundled)]
    [InlineData(null, false, "lacks AAC encoder", GstStackPolicy.Stack.System)]
    [InlineData("bundled", true, null, GstStackPolicy.Stack.Bundled)]
    [InlineData("bundled", false, null, GstStackPolicy.Stack.System)]
    [InlineData("system", true, "no libgstreamer", GstStackPolicy.Stack.System)]
    public void Choose(string? overrideValue, bool bundleLoads, string? systemProblem, GstStackPolicy.Stack expected) =>
        Assert.Equal(expected, GstStackPolicy.Choose(overrideValue, bundleLoads, systemProblem));
}
