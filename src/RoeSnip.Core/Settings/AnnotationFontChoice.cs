namespace RoeSnip.Core.Settings;

/// <summary>The text-annotation font to use: the saved one when it is installed, else the first
/// installed font of the OS's own UI families. Never rewrites the saved setting; a saved
/// "Segoe UI" off Windows is the old default, not a choice (the toolbar lists installed fonts only).</summary>
public static class AnnotationFontChoice
{
    public const string WindowsDefault = "Segoe UI";

    /// <summary>Preferred defaults, best first.</summary>
    public static IReadOnlyList<string> PreferredDefaults(bool windows, bool macOS) =>
        windows ? new[] { WindowsDefault, "Arial" }
        : macOS ? new[] { "Helvetica Neue", "SF Pro Text", "Helvetica", "Arial" }
        : new[] { "Adwaita Sans", "Cantarell", "Ubuntu", "Noto Sans", "DejaVu Sans", "Liberation Sans", "Inter" };

    /// <summary>The first installed preference, else the first installed font, else (no font list)
    /// the first preference.</summary>
    public static string Default(IReadOnlyCollection<string> installed, IReadOnlyList<string> preferred)
    {
        foreach (string name in preferred)
        {
            if (Find(installed, name) is { } hit) return hit;
        }
        return installed.Count > 0 ? installed.First() : preferred[0];
    }

    /// <summary><paramref name="saved"/> in its installed casing when installed (or when no font
    /// list could be read), else <see cref="Default"/>.</summary>
    public static string Resolve(string? saved, IReadOnlyCollection<string> installed, IReadOnlyList<string> preferred)
    {
        if (string.IsNullOrWhiteSpace(saved)) return Default(installed, preferred);
        if (installed.Count == 0) return saved;
        return Find(installed, saved) ?? Default(installed, preferred);
    }

    private static string? Find(IReadOnlyCollection<string> installed, string name) =>
        installed.FirstOrDefault(i => string.Equals(i, name, StringComparison.OrdinalIgnoreCase));
}
