using System.Diagnostics;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.Core.Sharing;

/// <summary>"Show in folder": selects the file in Explorer / Finder, and on Linux in the file manager
/// through org.freedesktop.FileManager1.ShowItems, opening its directory when no file manager
/// answers. Never throws; the Linux work runs on a worker thread.</summary>
public static class FileReveal
{
    public static void Show(string filePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", $"-R \"{filePath}\""));
            }
            else
            {
                _ = Task.Run(() => ShowLinux(filePath));
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: failed to open folder for {filePath}: {ex.Message}");
        }
    }

    private static void ShowLinux(string filePath)
    {
        if (UrlLauncher.RunDesktopProgram(ShowItemsCommand(filePath), $"show in folder {filePath}"))
        {
            return;
        }
        if (Path.GetDirectoryName(filePath) is { Length: > 0 } dir)
        {
            UrlLauncher.OpenFolderNow(dir, "show in folder");
        }
    }

    /// <summary>The gdbus call asking the session's file manager to select <paramref name="filePath"/>.
    /// The URI goes in a GVariant text string, so a quote is percent-encoded (still the same URI).</summary>
    public static string[] ShowItemsCommand(string filePath)
    {
        string uri = new Uri(Path.GetFullPath(filePath)).AbsoluteUri
            .Replace("\\", "%5C", StringComparison.Ordinal)
            .Replace("'", "%27", StringComparison.Ordinal);
        return
        [
            "gdbus", "call", "--session", "--timeout", "5",
            "--dest", "org.freedesktop.FileManager1",
            "--object-path", "/org/freedesktop/FileManager1",
            "--method", "org.freedesktop.FileManager1.ShowItems",
            $"['{uri}']", "",
        ];
    }
}
