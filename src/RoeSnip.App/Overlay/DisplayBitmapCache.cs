using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Imaging;

namespace RoeSnip.App.Overlay;

/// <summary>Builds each monitor's display bitmap on the thread pool as soon as its preview exists,
/// so the 8 MB to 15 MB copy per monitor overlaps the tone map and the dim instead of running one
/// monitor after another on the UI thread inside the window's Initialize. Bitmap construction needs
/// no UI thread (the GPU upload happens later, at first render).</summary>
internal static class DisplayBitmapCache
{
    private static readonly ConditionalWeakTable<SdrImage, Task<Bitmap>> s_pending = new();

    /// <summary>Starts building <paramref name="image"/>'s bitmap. Any thread.</summary>
    public static void Prepare(SdrImage image)
    {
        s_pending.AddOrUpdate(image, Task.Run(image.ToDisplayBitmap));
    }

    /// <summary>The prepared bitmap (waiting for it if still building), else a fresh one built here.
    /// <paramref name="waitedMs"/> is how long this call blocked.</summary>
    public static Bitmap Take(SdrImage image, out bool prepared, out long waitedMs)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        prepared = false;
        if (s_pending.TryGetValue(image, out var task))
        {
            s_pending.Remove(image);
            try
            {
                var bitmap = task.GetAwaiter().GetResult();
                prepared = true;
                waitedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                return bitmap;
            }
            catch (Exception ex)
            {
                FileLog.Write($"RoeSnip: prepared display bitmap failed ({ex.Message}); building it here");
            }
        }
        var built = image.ToDisplayBitmap();
        waitedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return built;
    }
}
