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
    public void ExtensionJs_CallsTheResidentOverDBusAndFallsBackToSpawning()
    {
        string js = GnomeShellExtension.ExtensionJs;
        Assert.Contains("'net.roelite.roesnip.Resident'", js);
        Assert.Contains("'Capture'", js);
        Assert.Contains("new GLib.Variant('(t)', [keyUs])", js);
        Assert.Contains("GLib.get_monotonic_time()", js);
        Assert.Contains("CALL_TIMEOUT_MS = 1000", js);
        Assert.Contains("this._spawn(command)", js);
        Assert.Contains("create_from_commandline", js);
        Assert.Contains("_closeMenus", js);
    }

    [Fact]
    public void Metadata_CarriesAVersionSoTheInstalledCopyIsRewritten()
    {
        var doc = System.Text.Json.JsonDocument.Parse(GnomeShellExtension.MetadataJson);
        Assert.True(doc.RootElement.GetProperty("version").GetInt32() >= 2);
    }

    [Fact]
    public void Sources_AreAscii()
    {
        Assert.All(GnomeShellExtension.ExtensionJs + GnomeShellExtension.MetadataJson, c => Assert.True(c < 128));
    }
}
