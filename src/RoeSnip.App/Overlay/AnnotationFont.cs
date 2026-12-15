using Avalonia.Media;
using RoeSnip.Core.Settings;

namespace RoeSnip.App.Overlay;

/// <summary>Text-annotation font against this machine's installed fonts (Core AnnotationFontChoice):
/// Segoe UI on Windows, the desktop's own UI family on Linux and macOS.</summary>
internal static class AnnotationFont
{
    private static readonly IReadOnlyList<string> Preferred =
        AnnotationFontChoice.PreferredDefaults(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    /// <summary>Installed family names; empty when the font list cannot be read.</summary>
    public static readonly Lazy<string[]> Installed = new(() =>
    {
        try
        {
            return FontManager.Current.SystemFonts
                .Select(f => f.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>(); // a corrupt font registration must not break text
        }
    });

    public static string Default => AnnotationFontChoice.Default(Installed.Value, Preferred);

    /// <summary>The saved font when installed, else <see cref="Default"/>.</summary>
    public static string Resolve(string? saved) => AnnotationFontChoice.Resolve(saved, Installed.Value, Preferred);
}
