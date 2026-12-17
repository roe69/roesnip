using System;
using System.Diagnostics;
using System.Threading;

namespace RoeSnip.App.AppShell;

/// <summary>The real key-press time of the capture being served, when the trigger carries one (the
/// GNOME Shell extension sends GLib.get_monotonic_time(), CLOCK_MONOTONIC microseconds, which is
/// also what Stopwatch.GetTimestamp reads on Linux). Latency lines call <see cref="ElapsedMs"/>
/// to report "key-to-..." next to their trigger-based numbers.</summary>
public static class KeyTimeClock
{
    /// <summary>A stamp older than this belongs to an earlier press (a later hotkey carries none).</summary>
    public const double MaxAgeMs = 10_000;

    private static long s_keyTicks;

    /// <summary>A key time in monotonic microseconds as Stopwatch ticks; 0 when unknown (0).</summary>
    public static long ToTicks(ulong keyTimeUs, long ticksPerSecond) =>
        keyTimeUs == 0 || ticksPerSecond <= 0 ? 0 : (long)(keyTimeUs * (ticksPerSecond / 1_000_000.0));

    /// <summary>Milliseconds from key ticks to now; null when unknown or in the future.</summary>
    public static double? ElapsedMs(long keyTicks, long nowTicks, long ticksPerSecond)
    {
        if (keyTicks == 0 || ticksPerSecond <= 0 || nowTicks < keyTicks)
        {
            return null;
        }

        return (nowTicks - keyTicks) * 1000.0 / ticksPerSecond;
    }

    /// <summary>Records the key time of the capture about to start (0 clears it) and returns its age
    /// now.</summary>
    public static double? Mark(ulong keyTimeUs)
    {
        long ticks = ToTicks(keyTimeUs, Stopwatch.Frequency);
        Volatile.Write(ref s_keyTicks, ticks);
        return ElapsedMs(ticks, Stopwatch.GetTimestamp(), Stopwatch.Frequency);
    }

    /// <summary>Milliseconds since the marked key press, or null when none is marked or it is stale.
    /// Does not clear it: one capture logs several lines.</summary>
    public static double? ElapsedMs()
    {
        double? ms = ElapsedMs(Volatile.Read(ref s_keyTicks), Stopwatch.GetTimestamp(), Stopwatch.Frequency);
        return ms is { } v && v <= MaxAgeMs ? v : null;
    }
}
