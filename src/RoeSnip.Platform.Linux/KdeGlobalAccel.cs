using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Tmds.DBus;

namespace RoeSnip.Platform.Linux;

/// <summary>QKeySequence on the bus: a struct of four combined Qt keys (0 = unused).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct KdeKeySequence
{
    public int[] Keys;
}

/// <summary>kglobalaccel. Plasma 6 (KF6) speaks key sequences; Plasma 5 the older int lists.</summary>
[DBusInterface("org.kde.KGlobalAccel")]
public interface IKGlobalAccel : IDBusObject
{
    Task<KdeKeySequence[]> shortcutKeysAsync(string[] actionId);
    Task setForeignShortcutKeysAsync(string[] actionId, KdeKeySequence[] keys);
    Task<int[]> shortcutAsync(string[] actionId);
    Task setForeignShortcutAsync(string[] actionId, int[] keys);
}

/// <summary>Reads and sets another component's global shortcuts through kglobalaccel, the same
/// store System Settings > Shortcuts writes; kglobalaccel applies and saves the change itself.
/// Each shortcut is a list of combined Qt keys (one per key sequence, single-key sequences only).
/// Not run on a KDE desktop yet.</summary>
[SupportedOSPlatform("linux")]
public sealed class KdeGlobalAccel : IDisposable
{
    private const string Service = "org.kde.kglobalaccel";
    private static readonly ObjectPath Path = new("/kglobalaccel");

    private readonly Connection _connection;
    private readonly IKGlobalAccel _proxy;
    private bool? _plasma6;

    private KdeGlobalAccel(Connection connection)
    {
        _connection = connection;
        _proxy = connection.CreateProxy<IKGlobalAccel>(Service, Path);
    }

    public static KdeGlobalAccel? TryOpen(out string why)
    {
        try
        {
            var connection = new Connection(Address.Session ?? throw new InvalidOperationException("no session bus"));
            connection.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            why = "";
            return new KdeGlobalAccel(connection);
        }
        catch (Exception ex)
        {
            why = ex.GetBaseException().Message;
            return null;
        }
    }

    /// <summary>The action's keys, or null when kglobalaccel could not be asked.</summary>
    public int[]? Read(string component, string action)
    {
        string[] id = { component, action, "", "" };
        try
        {
            if (_plasma6 != false)
            {
                try
                {
                    var sequences = Wait(_proxy.shortcutKeysAsync(id));
                    _plasma6 = true;
                    return sequences.Select(s => s.Keys is { Length: > 0 } k ? k[0] : 0).Where(k => k != 0).ToArray();
                }
                catch (DBusException ex) when (ex.ErrorName == "org.freedesktop.DBus.Error.UnknownMethod")
                {
                    _plasma6 = false;
                }
            }
            return Wait(_proxy.shortcutAsync(id)).Where(k => k != 0).ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public bool Write(string component, string action, int[] keys)
    {
        string[] id = { component, action, "", "" };
        try
        {
            if (_plasma6 != false)
            {
                Wait(_proxy.setForeignShortcutKeysAsync(id,
                    keys.Select(k => new KdeKeySequence { Keys = new[] { k, 0, 0, 0 } }).ToArray()));
            }
            else
            {
                Wait(_proxy.setForeignShortcutAsync(id, keys));
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose() => _connection.Dispose();

    // WaitAsync + GetResult rethrows the DBusException itself (Task.Wait would wrap it).
    private static T Wait<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();

    private static void Wait(Task task) => task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
}
