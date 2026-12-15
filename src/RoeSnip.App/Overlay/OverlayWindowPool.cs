using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Avalonia.Threading;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.App.Overlay;

/// <summary>Pre-built overlay windows, the Avalonia counterpart of the WPF app's
/// Overlay/OverlayWindowPool.cs: one window per monitor is constructed (XAML load, controls, the
/// platform window) while the app is idle, and a session takes one and calls
/// <see cref="OverlayWindow.Initialize"/> instead of constructing it on the hot path. Single-use,
/// like WPF's. Unlike WPF's, a pooled window is never shown before a session takes it: no
/// off-screen park and no first render ahead of time. That keeps it the same on every OS - Linux
/// needs FullScreen and _NET_WM_WINDOW_TYPE_UTILITY set before the first map (TryPlaceOnScreen
/// does both), and mutter may move a parked window onto a monitor. A pooled window is not tied to
/// a monitor until Initialize, so a monitor change needs no rebuild. UI thread only, except
/// <see cref="ScheduleRefill"/>.</summary>
internal static class OverlayWindowPool
{
    private static readonly Stack<OverlayWindow> s_ready = new();
    private static int s_refillScheduled;

    public static int Count => s_ready.Count;

    /// <summary>A pre-built window, or null (pool empty: the caller constructs one).</summary>
    public static OverlayWindow? TryTake() => s_ready.Count > 0 ? s_ready.Pop() : null;

    /// <summary>Tops the pool up to <paramref name="count"/> windows at ApplicationIdle. Any thread.
    /// Skipped while a session is open or a capture is in flight (it would delay that overlay);
    /// the end of every capture flow schedules the next refill.</summary>
    public static void ScheduleRefill(int count)
    {
        if (count <= 0 || Interlocked.Exchange(ref s_refillScheduled, 1) != 0)
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref s_refillScheduled, 0);
            if (OverlayController.IsSessionActive
                || (AppShell.CaptureGate.IsBusy && !Recording.RecordingOrchestrator.IsActive))
            {
                return;
            }
            Fill(count);
        }, DispatcherPriority.ApplicationIdle);
    }

    private static void Fill(int count)
    {
        if (s_ready.Count >= count)
        {
            return;
        }
        var watch = Stopwatch.StartNew();
        int built = 0;
        try
        {
            while (s_ready.Count < count)
            {
                s_ready.Push(new OverlayWindow());
                built++;
            }
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: overlay pool build failed (non-fatal, sessions construct their windows): {ex.Message}");
        }
        FileLog.Write($"RoeSnip: overlay pool built {built} window(s) in {watch.ElapsedMilliseconds} ms ({s_ready.Count} ready)");
    }
}
