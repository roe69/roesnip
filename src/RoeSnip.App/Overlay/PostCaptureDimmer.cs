using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.App.Overlay;

/// <summary>Linux and macOS counterpart of the Windows flash (FlashDimmer): the overlay's dim on
/// every monitor as soon as the capture has been read, covering the tone map and the overlay
/// windows' build and show (about 74 ms at p50 on the owner's 3-monitor GNOME box). It cannot
/// come earlier there: a Wayland/X11 screencast records our windows, and on macOS scksnap's
/// streams leave RoeSnip out only once ScreenCaptureKit lists a RoeSnip window ("RoeSnip not
/// listed yet"), so a dim shown before the read could end up in the screenshot.
///
/// One window per monitor, built while idle and used once (shown after the read, closed once the
/// overlay is up), like the overlay pool - never parked off-screen: mutter may move a parked
/// window onto a monitor. Linux: FullScreen and _NET_WM_WINDOW_TYPE_UTILITY before the first map,
/// as the overlay (otherwise GNOME keeps it inside the work area and animates it); mutter never
/// focuses a UTILITY window on map, and the window takes no pointer grab, so the pointer moves
/// freely. ShowActivated false everywhere. The overlay maps above it and is opaque, so the dim
/// closes 250 ms after its monitor's overlay is shown (no bright frame in between).
/// ROESNIP_NO_FLASH=1 turns it off. UI thread only.</summary>
internal static class PostCaptureDimmer
{
    private static readonly Color DimColor = Color.FromArgb(0x8A, 0x00, 0x00, 0x00); // OverlayWindow's DimPath fill
    private static readonly TimeSpan CloseAfterOverlay = TimeSpan.FromMilliseconds(250);

    private static readonly List<DimWindow> s_ready = new();
    private static readonly List<DimWindow> s_shown = new();
    private static IReadOnlyList<MonitorInfo>? s_lastMonitors;
    private static bool s_prepareScheduled;

    public static bool Enabled =>
        !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("ROESNIP_NO_FLASH") != "1";

    public static bool AnyVisible => s_shown.Count > 0;

    /// <summary>Builds (never shows) one window per monitor; drops windows for monitors that are
    /// gone. Cheap when they are already built.</summary>
    public static void Prepare(IReadOnlyList<MonitorInfo> monitors)
    {
        if (!Enabled || monitors.Count == 0)
        {
            return;
        }
        s_lastMonitors = monitors;
        for (int i = s_ready.Count - 1; i >= 0; i--)
        {
            if (!Contains(monitors, s_ready[i].Monitor))
            {
                CloseQuietly(s_ready[i]);
                s_ready.RemoveAt(i);
            }
        }
        foreach (var monitor in monitors)
        {
            if (FindReady(monitor) < 0)
            {
                s_ready.Add(new DimWindow(monitor));
            }
        }
    }

    /// <summary>Shows the dim on every captured monitor. Returns whether any is up.</summary>
    public static bool ShowAll(IReadOnlyList<MonitorInfo> monitors)
    {
        if (!Enabled || monitors.Count == 0)
        {
            return false;
        }
        var watch = Stopwatch.StartNew();
        s_lastMonitors = monitors;
        foreach (var monitor in monitors)
        {
            int index = FindReady(monitor);
            DimWindow window;
            if (index >= 0)
            {
                window = s_ready[index];
                s_ready.RemoveAt(index);
            }
            else
            {
                window = new DimWindow(monitor); // not prepared (first capture, monitor change)
            }
            try
            {
                if (!window.PlaceAndShow())
                {
                    CloseQuietly(window);
                    continue;
                }
                s_shown.Add(window);
            }
            catch (Exception ex)
            {
                FileLog.Write($"RoeSnip: dim after capture failed on {monitor.DeviceName} (non-fatal): {ex.Message}");
                CloseQuietly(window);
            }
        }
        if (s_shown.Count > 0)
        {
            FileLog.Write($"RoeSnip: dim after capture shown on {s_shown.Count} monitor(s) in {watch.ElapsedMilliseconds} ms");
        }
        return s_shown.Count > 0;
    }

    /// <summary>That monitor's overlay window has been shown: close its dim once the overlay is
    /// surely composited above it.</summary>
    public static void HideForMonitor(string deviceName)
    {
        foreach (var window in s_shown.ToArray())
        {
            if (string.Equals(window.Monitor.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
            {
                DispatcherTimer.RunOnce(() => Close(window), CloseAfterOverlay);
            }
        }
    }

    /// <summary>Every overlay of the session is shown: close what is left (a monitor whose overlay
    /// found no matching screen) with the same delay.</summary>
    public static void HideAllSoon()
    {
        if (s_shown.Count > 0)
        {
            DispatcherTimer.RunOnce(HideAll, CloseAfterOverlay);
        }
    }

    /// <summary>Closes every shown dim now (session end, failed or cancelled flow).</summary>
    public static void HideAll()
    {
        foreach (var window in s_shown.ToArray())
        {
            Close(window);
        }
    }

    /// <summary>Builds the next set at ApplicationIdle (the shown ones are single-use).</summary>
    public static void SchedulePrepare()
    {
        if (!Enabled || s_prepareScheduled || s_lastMonitors is not { } monitors)
        {
            return;
        }
        s_prepareScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            s_prepareScheduled = false;
            if (!OverlayController.IsSessionActive && !AppShell.CaptureGate.IsBusy)
            {
                Prepare(monitors);
            }
        }, DispatcherPriority.ApplicationIdle);
    }

    private static void Close(DimWindow window)
    {
        if (s_shown.Remove(window))
        {
            CloseQuietly(window);
        }
    }

    private static void CloseQuietly(DimWindow window)
    {
        try { window.Close(); }
        catch (Exception ex) { FileLog.Write($"RoeSnip: closing a dim window failed: {ex.Message}"); }
    }

    private static int FindReady(MonitorInfo monitor)
    {
        for (int i = 0; i < s_ready.Count; i++)
        {
            if (Same(s_ready[i].Monitor, monitor))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool Contains(IReadOnlyList<MonitorInfo> monitors, MonitorInfo monitor)
    {
        foreach (var m in monitors)
        {
            if (Same(m, monitor))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Same(MonitorInfo a, MonitorInfo b) =>
        string.Equals(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase) && a.BoundsPx == b.BoundsPx;

    private sealed class DimWindow : Window
    {
        public MonitorInfo Monitor { get; }

        public DimWindow(MonitorInfo monitor)
        {
            Monitor = monitor;
            WindowDecorations = WindowDecorations.None;
            CanResize = false;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Cursor = StandardCursors.Of(StandardCursorType.Cross);
            Content = new Border { Background = new SolidColorBrush(DimColor) };
        }

        /// <summary>Same placement as OverlayWindow.TryPlaceOnScreen: the Avalonia screen with these
        /// exact bounds, position and DIP size before the first map. False when none matches.</summary>
        public bool PlaceAndShow()
        {
            var bounds = Monitor.BoundsPx;
            Screen? match = null;
            foreach (var screen in Screens.All)
            {
                var b = screen.Bounds;
                if (b.X == bounds.Left && b.Y == bounds.Top && b.Width == bounds.Width && b.Height == bounds.Height)
                {
                    match = screen;
                    break;
                }
            }
            if (match is null)
            {
                return false;
            }
            double scale = match.Scaling > 0 ? match.Scaling : 1.0;
            Position = new PixelPoint(bounds.Left, bounds.Top);
            Width = bounds.Width / scale;
            Height = bounds.Height / scale;
            if (OperatingSystem.IsLinux())
            {
#if LINUX_BACKEND
                if (TryGetPlatformHandle() is { } handle)
                {
                    RoeSnip.Platform.Linux.X11WindowType.Set(handle.Handle, "_NET_WM_WINDOW_TYPE_UTILITY");
                }
#endif
                WindowState = WindowState.FullScreen;
            }
            Show();
            return true;
        }
    }
}
