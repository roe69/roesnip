using System.Runtime.Versioning;
using RoeSnip.Core.Diagnostics;
using Tmds.DBus;

namespace RoeSnip.Platform.Linux;

/// <summary>Tmds.DBus proxy for <c>org.freedesktop.login1.Manager</c> on the system bus. Public:
/// Tmds.DBus emits the proxy into a dynamic assembly that must see the interface.</summary>
[DBusInterface("org.freedesktop.login1.Manager")]
public interface ILogin1Manager : IDBusObject
{
    Task<IDisposable> WatchPrepareForSleepAsync(Action<bool> handler, Action<Exception>? onError = null);
}

/// <summary>Linux counterpart of Platform.Windows' SuspendResumeNotifications: logind's
/// PrepareForSleep(false) is sent once the machine has resumed. One system-bus connection for the
/// process; the callback runs on a Tmds.DBus thread.</summary>
[SupportedOSPlatform("linux")]
public static class SleepResumeWatch
{
    private static Connection? s_connection;
    private static IDisposable? s_watch;

    /// <summary>Starts watching in the background; <paramref name="onResumed"/> gets a source name. Never throws.</summary>
    public static void Register(Action<string> onResumed)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var address = Address.System ?? throw new InvalidOperationException("no system bus");
                var connection = new Connection(address);
                await connection.ConnectAsync().ConfigureAwait(false);
                var manager = connection.CreateProxy<ILogin1Manager>("org.freedesktop.login1", new ObjectPath("/org/freedesktop/login1"));
                s_watch = await manager.WatchPrepareForSleepAsync(
                    start =>
                    {
                        if (start) FileLog.Write("RoeSnip: logind PrepareForSleep(true): going to sleep");
                        else onResumed("logind PrepareForSleep");
                    },
                    ex => FileLog.Write($"RoeSnip: logind sleep watch error: {ex.Message}")).ConfigureAwait(false);
                s_connection = connection;
                FileLog.Write("RoeSnip: watching logind for resume from sleep");
            }
            catch (Exception ex)
            {
                FileLog.Write($"RoeSnip: logind sleep watch unavailable (no resume re-warm): {ex.Message}");
            }
        });
    }

    /// <summary>True on Wayland when no snapshot screencast is open (GNOME closes it at lock). A
    /// re-warm must then not capture: the reopen would ask for a restore the lock screen hides.</summary>
    public static bool ScreenCastClosed => ScreenCastSession.IsWaylandSession && !ScreenCastSession.Snapshot.IsLive;

    public static void Unregister()
    {
        try { s_watch?.Dispose(); } catch (Exception) { }
        try { s_connection?.Dispose(); } catch (Exception) { }
        s_watch = null;
        s_connection = null;
    }
}
