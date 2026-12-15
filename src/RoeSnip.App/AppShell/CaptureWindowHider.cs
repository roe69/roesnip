using Avalonia.Controls;
using Avalonia.Threading;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.App.AppShell;

/// <summary>Linux stand-in for WDA_EXCLUDEFROMCAPTURE / ScreenCaptureKit's own-app exclusion: X11
/// and Wayland screencasts record every window, so the windows that can be up when a capture runs
/// (toasts, the share result, the colour picker during a re-pick) are hidden before the capture
/// reads pixels and shown again after. Nothing is tracked or waited for on Windows and macOS, and
/// a capture with none of these windows up pays nothing.</summary>
internal static class CaptureWindowHider
{
    private static readonly List<Window> s_tracked = new(); // UI thread only

    /// <summary>Hides <paramref name="window"/> during captures for as long as it is open.</summary>
    public static void Track(Window window)
    {
        if (!OperatingSystem.IsLinux()) return;
        s_tracked.Add(window);
        window.Closed += (_, _) => s_tracked.Remove(window);
    }

    /// <summary>UI thread. Hides every tracked visible window; null when none is up.</summary>
    public static Hidden? HideVisible()
    {
        if (s_tracked.Count == 0) return null;
        var visible = s_tracked.Where(w => w.IsVisible).ToList();
        if (visible.Count == 0) return null;

        var native = new List<(nint Xid, RectPhysical Bounds)>(visible.Count);
        foreach (var w in visible)
        {
            double scale = w.RenderScaling;
            var size = w.FrameSize ?? w.ClientSize;
            native.Add((w.TryGetPlatformHandle()?.Handle ?? 0, RectPhysical.FromSize(
                w.Position.X, w.Position.Y, (int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale))));
            w.Hide();
        }
        return new Hidden(visible, native);
    }

    internal sealed class Hidden
    {
        private readonly List<Window> _windows;
        private readonly List<(nint Xid, RectPhysical Bounds)> _native;
        private bool _shown;

        public Hidden(List<Window> windows, List<(nint Xid, RectPhysical Bounds)> native)
        {
            _windows = windows;
            _native = native;
        }

        /// <summary>Off the UI thread, before the capture: blocks until the windows are off screen.</summary>
        public void WaitUntilOffScreen()
        {
#if LINUX_BACKEND
            if (!OperatingSystem.IsLinux()) return;
            try
            {
                RoeSnip.Platform.Linux.OwnWindowCaptureSync.WaitUntilOffScreen(_native);
            }
            catch (Exception ex)
            {
                FileLog.Write($"RoeSnip: waiting for own windows to leave the screen failed ({ex.Message})");
            }
#endif
        }

        /// <summary>Shows the windows that are still open again. Safe from any thread, once.</summary>
        public void Reshow() => Dispatcher.UIThread.Post(() =>
        {
            if (_shown) return;
            _shown = true;
            foreach (var w in _windows)
            {
                if (s_tracked.Contains(w)) w.Show();
            }
        });
    }
}
