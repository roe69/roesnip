using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.Platform.Linux;

/// <summary>X11 and Wayland have no per-window capture exclusion, so the app hides its own windows
/// before a capture and calls this (off the UI thread) to wait until they are off the screen the
/// capture reads: the X server has unmapped them, then on Wayland every running screencast node
/// under them has a frame presented after the unmap (an idle node is woken by the capture itself,
/// which already waits for a fresh frame), on X11 the compositor has had two frames to repaint.</summary>
[SupportedOSPlatform("linux")]
public static class OwnWindowCaptureSync
{
    private const string LibX11 = "libX11.so.6";
    private const int IsViewable = 2;
    private const int MapStateOffset = 92; // XWindowAttributes.map_state on LP64
    private const int AttributesSize = 136;
    private static readonly TimeSpan UnmapTimeout = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromMilliseconds(150);

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(IntPtr displayName);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern int XGetWindowAttributes(IntPtr display, nuint window, IntPtr attributes);

    /// <summary><paramref name="windows"/> are the hidden windows' X ids and pixel bounds.</summary>
    public static void WaitUntilOffScreen(IReadOnlyList<(nint Xid, RectPhysical Bounds)> windows)
    {
        var watch = Stopwatch.StartNew();
        bool unmapped = WaitUnmapped(windows);
        long notBefore = OwnWindowCaptureWait.NotBeforeNs(SpaFrameClock.NowNs());

        string how;
        if (ScreenCastSession.IsWaylandSession)
        {
            how = WaitForCleanFrames(windows, notBefore);
        }
        else
        {
            double hz = Math.Max(X11RefreshRate.MaxHz() ?? 60, 30);
            Thread.Sleep(TimeSpan.FromSeconds(2 / hz));
            how = $"two {hz:0} Hz frames";
        }
        FileLog.Write($"RoeSnip: hid {windows.Count} own window(s) for the capture in {watch.ElapsedMilliseconds} ms " +
            $"(unmapped {(unmapped ? "yes" : "timed out")}, {how})");
    }

    private static bool WaitUnmapped(IReadOnlyList<(nint Xid, RectPhysical Bounds)> windows)
    {
        IntPtr display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return false;
        IntPtr attrs = Marshal.AllocHGlobal(AttributesSize);
        try
        {
            var deadline = Stopwatch.StartNew();
            while (true)
            {
                bool anyViewable = false;
                foreach (var w in windows)
                {
                    // A round trip: the reply is sent after the server handled the app's unmap.
                    // 0 = the window is gone (BadWindow goes to the process's non-fatal handler).
                    if (w.Xid != 0 && XGetWindowAttributes(display, (nuint)w.Xid, attrs) != 0
                        && Marshal.ReadInt32(attrs, MapStateOffset) == IsViewable)
                    {
                        anyViewable = true;
                        break;
                    }
                }
                if (!anyViewable) return true;
                if (deadline.Elapsed > UnmapTimeout) return false;
                Thread.Sleep(2);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(attrs);
            XCloseDisplay(display);
        }
    }

    private static string WaitForCleanFrames(IReadOnlyList<(nint Xid, RectPhysical Bounds)> windows, long notBefore)
    {
        var live = ScreenCastSession.Snapshot.CurrentLive;
        if (live is null) return "no screencast open";

        var monitors = X11Capturer.EnumerateMonitorsViaRandR();
        var rects = windows.Select(w => w.Bounds).ToList();
        int waited = 0, clean = 0, idle = 0;
        var deadline = Stopwatch.StartNew();
        foreach (var monitor in OwnWindowCaptureWait.MonitorsUnder(rects, monitors))
        {
            if (live.StreamFor(monitor, monitors) is not { } geometry) continue;
            if (!live.IsAwake(geometry.NodeId))
            {
                idle++; // the capture's wake waits for a frame drawn after now
                continue;
            }
            var stream = live.GetStream(geometry.NodeId);
            if (stream is null) continue;
            waited++;
            // The hide damaged this monitor, so a running node sends a frame without the window.
            while (!OwnWindowCaptureWait.IsClean(stream.PresentedNs, notBefore))
            {
                var left = FrameTimeout - deadline.Elapsed;
                if (left <= TimeSpan.Zero || !stream.WaitForFrameAfter(stream.Sequence, left)) break;
            }
            if (OwnWindowCaptureWait.IsClean(stream.PresentedNs, notBefore)) clean++;
        }
        return $"{clean}/{waited} running node(s) presented a frame without them, {idle} idle";
    }
}
