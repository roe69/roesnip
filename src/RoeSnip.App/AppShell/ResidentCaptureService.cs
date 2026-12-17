#if LINUX_BACKEND
using System;
using System.Threading.Tasks;
using RoeSnip.Core.Diagnostics;
using Tmds.DBus;

namespace RoeSnip.App.AppShell;

/// <summary>The resident's session-bus object. Public: Tmds.DBus emits its proxy into a dynamic
/// assembly that must see the interface.</summary>
[DBusInterface("net.roelite.roesnip.Resident")]
public interface IResidentCapture : IDBusObject
{
    /// <summary>Same as the single-instance TriggerCapture signal; the argument is the key time in
    /// CLOCK_MONOTONIC microseconds (0 = unknown).</summary>
    Task CaptureAsync(ulong keyTimeUs);

    Task PingAsync();
}

/// <summary>Lets the GNOME Shell extension reach the resident directly on a key press, instead of
/// spawning a second RoeSnip process (AppImage mount + .NET start, 100+ ms) just to poke it. Its own
/// small connection: it owns a well-known name, which the portal identity connection must not.</summary>
public sealed class ResidentCaptureService : IResidentCapture, IDisposable
{
    public const string BusName = "net.roelite.roesnip.Resident";
    public static readonly ObjectPath Path = new("/net/roelite/roesnip/Resident");

    private readonly Action<ulong> _onCapture;
    private Connection? _connection;

    private ResidentCaptureService(Action<ulong> onCapture) => _onCapture = onCapture;

    public ObjectPath ObjectPath => Path;

    /// <summary>Connects, exports the object and takes the name; null (logged) when there is no
    /// session bus or the name is taken. <paramref name="onCapture"/> runs on a bus thread.</summary>
    public static async Task<ResidentCaptureService?> StartAsync(Action<ulong> onCapture)
    {
        var service = new ResidentCaptureService(onCapture);
        try
        {
            string? address = Address.Session;
            if (string.IsNullOrEmpty(address))
            {
                return null;
            }

            var connection = new Connection(address);
            service._connection = connection;
            await connection.ConnectAsync().ConfigureAwait(false);
            await connection.RegisterObjectAsync(service).ConfigureAwait(false);
            await connection.RegisterServiceAsync(BusName).ConfigureAwait(false);
            FileLog.Write($"RoeSnip: D-Bus capture service {BusName} ready");
            return service;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: D-Bus capture service not started: {ex.Message}");
            service.Dispose();
            return null;
        }
    }

    public Task CaptureAsync(ulong keyTimeUs)
    {
        try { _onCapture(keyTimeUs); }
        catch (Exception ex) { FileLog.Write($"RoeSnip: D-Bus capture request failed: {ex.Message}"); }
        return Task.CompletedTask;
    }

    public Task PingAsync() => Task.CompletedTask;

    public void Dispose()
    {
        try { _connection?.Dispose(); }
        catch { /* shutting down */ }
        _connection = null;
    }
}
#endif
