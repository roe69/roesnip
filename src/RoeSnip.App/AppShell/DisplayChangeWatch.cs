using System;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Threading;
using RoeSnip.Core.Diagnostics;

namespace RoeSnip.App.AppShell;

/// <summary>A monitor added, removed, moved or re-moded while the resident runs. Windows:
/// SystemEvents.DisplaySettingsChanged, as the WPF app (WM_DISPLAYCHANGE on SystemEvents' own
/// window). Linux and macOS: Avalonia's Screens.Changed (XRandR on X11 and XWayland, NSScreen on
/// macOS) through one window that is never shown. A burst of events (a dock, a wake retraining DP
/// links one by one) calls back once, 1 s after the last one, on a thread-pool thread.
/// Start and Stop on the UI thread.</summary>
internal static class DisplayChangeWatch
{
    private static Timer? s_debounce;
    private static Action? s_onChanged;
    private static Window? s_screensProbe;
    private static EventHandler? s_systemEventsHandler;
    private static string s_lastSource = "";

    public static void Start(Action onChanged)
    {
        if (s_debounce is not null)
        {
            return;
        }
        s_onChanged = onChanged;
        s_debounce = new Timer(_ => Fire(), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                s_systemEventsHandler = (_, _) => Note("display settings changed");
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += s_systemEventsHandler;
                FileLog.Write("RoeSnip: display change watch on (DisplaySettingsChanged)");
                return;
            }
#endif
            // Screens works on a window that was never shown: X11 and macOS report screens per
            // platform, not per mapped window.
            s_screensProbe = new Window { ShowInTaskbar = false, ShowActivated = false, Width = 1, Height = 1 };
            s_screensProbe.Screens.Changed += (_, _) => Note("screens changed");
            FileLog.Write("RoeSnip: display change watch on (Screens.Changed)");
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: display change watch unavailable (a monitor change is picked up by the next capture): {ex.Message}");
        }
    }

    public static void Stop()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows() && s_systemEventsHandler is not null)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= s_systemEventsHandler;
        }
#endif
        s_systemEventsHandler = null;
        try { s_screensProbe?.Close(); } catch { /* exiting anyway */ }
        s_screensProbe = null;
        s_debounce?.Dispose();
        s_debounce = null;
    }

    private static void Note(string source)
    {
        s_lastSource = source;
        s_debounce?.Change(1_000, Timeout.Infinite);
    }

    private static void Fire()
    {
        FileLog.Write($"RoeSnip: monitors changed ({s_lastSource}); refreshing the monitor list and capture state");
        Dispatcher.UIThread.Post(() =>
        {
            if (s_screensProbe is { } probe)
            {
                ScreenWorkAreas.Refresh(probe.Screens.All);
            }
        });
        try
        {
            s_onChanged?.Invoke();
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: monitor change refresh failed (non-fatal): {ex.Message}");
        }
    }
}
