namespace RoeSnip.Core.Capture;

/// <summary>Pure parts of hiding RoeSnip's own windows before a Linux capture (no per-window capture
/// exclusion on X11/Wayland): which monitors a hidden window covered, and how new a screencast frame
/// must be to have been painted without it.</summary>
public static class OwnWindowCaptureWait
{
    /// <summary>A frame presented within one 60 Hz interval of the unmap may have been painted
    /// before the compositor saw it (presentation trails the paint by up to a frame).</summary>
    public const long PaintMarginNs = 17_000_000;

    /// <summary>Monitors whose bounds intersect any of <paramref name="windows"/>; only their
    /// frames can show a hidden window.</summary>
    public static IReadOnlyList<MonitorInfo> MonitorsUnder(
        IReadOnlyList<RectPhysical> windows, IReadOnlyList<MonitorInfo> monitors)
    {
        var hit = new List<MonitorInfo>();
        foreach (var m in monitors)
        {
            foreach (var w in windows)
            {
                if (Intersects(w, m.BoundsPx))
                {
                    hit.Add(m);
                    break;
                }
            }
        }
        return hit;
    }

    /// <summary>The oldest presentation time (CLOCK_MONOTONIC ns) a frame may carry and still be
    /// trusted to be painted after the windows were unmapped at <paramref name="unmappedNs"/>.</summary>
    public static long NotBeforeNs(long unmappedNs) => unmappedNs + PaintMarginNs;

    /// <summary>True when a stream's newest frame already postdates the hide.</summary>
    public static bool IsClean(long presentedNs, long notBeforeNs) => presentedNs >= notBeforeNs;

    private static bool Intersects(RectPhysical a, RectPhysical b)
        => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}
