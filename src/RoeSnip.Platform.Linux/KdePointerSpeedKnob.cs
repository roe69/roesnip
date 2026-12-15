using System.Runtime.Versioning;
using RoeSnip.Core.Overlay;
using Tmds.DBus;

namespace RoeSnip.Platform.Linux;

[DBusInterface("org.kde.KWin.InputDeviceManager")]
public interface IKwinInputDeviceManager : IDBusObject
{
    Task<T> GetAsync<T>(string prop);
}

[DBusInterface("org.kde.KWin.InputDevice")]
public interface IKwinInputDevice : IDBusObject
{
    Task<T> GetAsync<T>(string prop);
    Task SetAsync(string prop, object val);
}

/// <summary>KDE Plasma on Wayland: KWin's per-device libinput settings over D-Bus (what the
/// Mouse/Touchpad settings pages write; KWin applies them live). Same mapping as GNOME: a mouse on
/// the adaptive profile goes flat while scaling, a touchpad keeps its profile. Keys are
/// "sysname.accel" / "sysname.flat". Not run on a KDE desktop yet.</summary>
[SupportedOSPlatform("linux")]
internal sealed class KdePointerSpeedKnob : IPointerSpeedKnob
{
    private const string Service = "org.kde.KWin";
    private const string ManagerPath = "/org/kde/KWin/InputDevice";
    private const string Accel = ".accel", Flat = ".flat", Touchpad = ".touchpad";

    private readonly Connection _connection;

    private KdePointerSpeedKnob(Connection connection) => _connection = connection;

    public string Name => "KWin input devices";

    public static KdePointerSpeedKnob? TryCreate(out string why)
    {
        try
        {
            var connection = new Connection(Address.Session ?? throw new InvalidOperationException("no session bus"));
            connection.ConnectAsync().GetAwaiter().GetResult();
            var knob = new KdePointerSpeedKnob(connection);
            if (knob.ReadAll() is not { Count: > 0 })
            {
                connection.Dispose();
                why = "KWin lists no pointer device with acceleration";
                return null;
            }
            why = "";
            return knob;
        }
        catch (Exception ex)
        {
            why = $"KWin input devices not reachable: {ex.Message}";
            return null;
        }
    }

    public IReadOnlyDictionary<string, string>? ReadAll()
    {
        try
        {
            var manager = _connection.CreateProxy<IKwinInputDeviceManager>(Service, new ObjectPath(ManagerPath));
            string[] names = manager.GetAsync<string[]>("devicesSysNames").GetAwaiter().GetResult();
            var values = new Dictionary<string, string>();
            foreach (string sys in names)
            {
                var device = Device(sys);
                if (!device.GetAsync<bool>("pointer").GetAwaiter().GetResult()
                    || !device.GetAsync<bool>("supportsPointerAcceleration").GetAwaiter().GetResult())
                {
                    continue;
                }
                values[sys + Accel] = PointerSpeedMath.Format(device.GetAsync<double>("pointerAcceleration").GetAwaiter().GetResult());
                values[sys + Flat] = Bool(device.GetAsync<bool>("pointerAccelerationProfileFlat").GetAwaiter().GetResult());
                values[sys + Touchpad] = Bool(device.GetAsync<bool>("touchpad").GetAwaiter().GetResult());
            }
            return values;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public string? Read(string key)
    {
        try
        {
            var (sys, prop) = Split(key);
            var device = Device(sys);
            return prop == "pointerAcceleration"
                ? PointerSpeedMath.Format(device.GetAsync<double>(prop).GetAwaiter().GetResult())
                : Bool(device.GetAsync<bool>(prop).GetAwaiter().GetResult());
        }
        catch (Exception)
        {
            return null;
        }
    }

    public bool Write(string key, string value)
    {
        try
        {
            var (sys, prop) = Split(key);
            object val = prop == "pointerAcceleration"
                ? (PointerSpeedMath.TryParse(value, out double d) ? d : 0.0)
                : value == "true";
            Device(sys).SetAsync(prop, val).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public IReadOnlyDictionary<string, string> Targets(IReadOnlyDictionary<string, string> originals, double factor)
    {
        var targets = new Dictionary<string, string>();
        foreach (var (key, value) in originals)
        {
            if (!key.EndsWith(Accel, StringComparison.Ordinal))
            {
                continue;
            }
            string sys = key[..^Accel.Length];
            PointerSpeedMath.TryParse(value, out double speed);
            bool flat = originals.GetValueOrDefault(sys + Flat) == "true";
            bool touchpad = originals.GetValueOrDefault(sys + Touchpad) == "true";
            if (flat)
            {
                targets[key] = PointerSpeedMath.Format(PointerSpeedMath.FlatSpeed(speed, factor));
            }
            else if (touchpad)
            {
                targets[key] = PointerSpeedMath.Format(PointerSpeedMath.TouchpadAdaptiveSpeed(speed, factor));
            }
            else
            {
                targets[sys + Flat] = "true";
                targets[key] = PointerSpeedMath.Format(PointerSpeedMath.FlatSpeed(0.0, factor));
            }
        }
        return targets;
    }

    private IKwinInputDevice Device(string sys) =>
        _connection.CreateProxy<IKwinInputDevice>(Service, new ObjectPath(ManagerPath + "/" + sys));

    private static (string Sys, string Prop) Split(string key)
    {
        int dot = key.LastIndexOf('.');
        string suffix = key[dot..];
        string prop = suffix switch
        {
            Accel => "pointerAcceleration",
            Flat => "pointerAccelerationProfileFlat",
            _ => "touchpad",
        };
        return (key[..dot], prop);
    }

    private static string Bool(bool b) => b ? "true" : "false";
}
