using System;
using System.Collections.Generic;
using System.Reflection;
using Avalonia;
using Avalonia.Platform;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.App.AppShell;

/// <summary>Corrects Avalonia's cached <see cref="Screen.WorkingArea"/> on X11. Avalonia 12 reads
/// _NET_WORKAREA only when XRandR reports a change, and mutter updates that property a few ms
/// after some of those reports. A read that loses the race keeps the previous layout's area until
/// the next monitor change, and every popup (menus, dropdowns) is then pushed into that area, far
/// from its button. Windows and macOS read bounds and work area together, so they cannot go
/// stale this way.</summary>
public static class ScreenWorkAreas
{
    /// <summary>UI thread. No-op off Linux.</summary>
    public static void Refresh(IReadOnlyList<Screen> screens)
    {
#if LINUX_BACKEND
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        try
        {
            if (RoeSnip.Platform.Linux.X11WorkArea.Read() is not { } area)
            {
                return;
            }
            var desktop = new PixelRect(area.X, area.Y, area.Width, area.Height);
            foreach (var screen in screens)
            {
                var current = ForScreen(screen.Bounds, desktop);
                if (screen.WorkingArea == current)
                {
                    continue;
                }
                FileLog.Write($"RoeSnip: stale work area on {screen.DisplayName}: {screen.WorkingArea} -> {current}");
                // The setter is not public.
                typeof(Screen).GetProperty(nameof(Screen.WorkingArea))!
                    .GetSetMethod(nonPublic: true)!.Invoke(screen, new object[] { current });
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: work area refresh failed (non-fatal): {ex.GetType().Name}: {ex.Message}");
        }
#endif
    }

    /// <summary>The same rule Avalonia uses: the part of the desktop's work area on this monitor,
    /// or the whole monitor when they do not overlap.</summary>
    public static PixelRect ForScreen(PixelRect bounds, PixelRect desktopWorkArea)
    {
        var area = bounds.Intersect(desktopWorkArea);
        return area.Width > 0 && area.Height > 0 ? area : bounds;
    }
}
