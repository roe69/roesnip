using RoeSnip.Core.Settings;
using Xunit;

namespace RoeSnip.Core.Tests;

public class AnnotationFontChoiceTests
{
    private static readonly IReadOnlyList<string> Linux = AnnotationFontChoice.PreferredDefaults(windows: false, macOS: false);
    private static readonly IReadOnlyList<string> Mac = AnnotationFontChoice.PreferredDefaults(windows: false, macOS: true);
    private static readonly IReadOnlyList<string> Windows = AnnotationFontChoice.PreferredDefaults(windows: true, macOS: false);

    [Fact]
    public void Windows_keeps_Segoe_UI()
    {
        Assert.Equal("Segoe UI", AnnotationFontChoice.Resolve("Segoe UI", new[] { "Arial", "Segoe UI" }, Windows));
    }

    [Fact]
    public void A_missing_Segoe_UI_becomes_the_desktop_font()
    {
        var installed = new[] { "DejaVu Sans", "Cantarell", "Noto Sans" };
        Assert.Equal("Cantarell", AnnotationFontChoice.Resolve("Segoe UI", installed, Linux));
        Assert.Equal("Helvetica Neue", AnnotationFontChoice.Resolve("Segoe UI", new[] { "Arial", "Helvetica Neue" }, Mac));
    }

    [Fact]
    public void An_installed_saved_font_is_never_changed()
    {
        var installed = new[] { "Cantarell", "Fira Code" };
        Assert.Equal("Fira Code", AnnotationFontChoice.Resolve("fira code", installed, Linux));
    }

    [Fact]
    public void No_preference_installed_takes_the_first_installed_font()
    {
        Assert.Equal("Fira Code", AnnotationFontChoice.Resolve("Segoe UI", new[] { "Fira Code" }, Linux));
    }

    [Fact]
    public void An_unreadable_font_list_keeps_the_saved_font()
    {
        Assert.Equal("Segoe UI", AnnotationFontChoice.Resolve("Segoe UI", Array.Empty<string>(), Linux));
        Assert.Equal(Linux[0], AnnotationFontChoice.Resolve(null, Array.Empty<string>(), Linux));
    }
}
