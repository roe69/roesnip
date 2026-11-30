using System.Linq;
using RoeSnip.App.AppShell;
using Xunit;

namespace RoeSnip.App.Tests;

/// <summary>The bundled GNOME Shell extension that keeps PrintScreen working over shell menus.</summary>
public class GnomeShellExtensionTests
{
    [Theory]
    [InlineData("({'uuid': <'roesnip@roelite.net'>, 'state': <1.0>, 'type': <2.0>},)", true)]
    [InlineData("({'state': <double 1.0>},)", true)]
    [InlineData("({'uuid': <'roesnip@roelite.net'>, 'state': <2.0>},)", false)]
    [InlineData("({'state': <3.0>},)", false)]
    [InlineData("({'state': <10.0>},)", false)]
    [InlineData("(@a{sv} {},)", false)]
    [InlineData(null, false)]
    public void IsActiveInfo_OnlyStateOne(string? reply, bool expected)
    {
        Assert.Equal(expected, GnomeShellExtension.IsActiveInfo(reply));
    }

    [Fact]
    public void Metadata_NamesTheUuidAndKeepsRunningAcrossScreenLock()
    {
        var doc = System.Text.Json.JsonDocument.Parse(GnomeShellExtension.MetadataJson);
        Assert.Equal(GnomeShellExtension.Uuid, doc.RootElement.GetProperty("uuid").GetString());
        var modes = doc.RootElement.GetProperty("session-modes").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("unlock-dialog", modes);
    }

    [Fact]
    public void Sources_AreAscii()
    {
        Assert.All(GnomeShellExtension.ExtensionJs + GnomeShellExtension.MetadataJson, c => Assert.True(c < 128));
    }
}
