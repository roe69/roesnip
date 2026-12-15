using System.Diagnostics;
using System.Runtime.Versioning;
using RoeSnip.Core.Overlay;

namespace RoeSnip.Platform.Linux;

/// <summary>GNOME's pointer speed through `gsettings` (mutter applies it live to every mouse or
/// touchpad, no root). A mouse on a non-flat profile is switched to flat while scaling: libinput's
/// adaptive mouse curve keeps slow moves 1:1 at any speed setting. A touchpad keeps its profile
/// (its adaptive curve has a speed factor that reaches 0.05).</summary>
[SupportedOSPlatform("linux")]
internal sealed class GnomePointerSpeedKnob : IPointerSpeedKnob
{
    private const string Mouse = "org.gnome.desktop.peripherals.mouse";
    private const string Touchpad = "org.gnome.desktop.peripherals.touchpad";
    internal const string MouseSpeed = "mouse.speed", MouseProfile = "mouse.accel-profile";
    internal const string TouchpadSpeed = "touchpad.speed", TouchpadProfile = "touchpad.accel-profile";

    public string Name => "GNOME gsettings";

    public static bool IsAvailable() => Run("get", Mouse, "speed") is not null;

    public IReadOnlyDictionary<string, string>? ReadAll()
    {
        var values = new Dictionary<string, string>();
        foreach (string key in new[] { MouseSpeed, MouseProfile, TouchpadSpeed, TouchpadProfile })
        {
            string? value = Read(key);
            if (value is null)
            {
                return null;
            }
            values[key] = value;
        }
        return values;
    }

    public string? Read(string key)
    {
        var (schema, name) = Split(key);
        string? raw = Run("get", schema, name);
        if (raw is null)
        {
            return null;
        }
        if (name == "speed")
        {
            return PointerSpeedMath.TryParse(raw, out double v) ? PointerSpeedMath.Format(v) : null;
        }
        return raw.Trim().Trim('\'');
    }

    public bool Write(string key, string value)
    {
        var (schema, name) = Split(key);
        return Run("set", schema, name, value) is not null;
    }

    public IReadOnlyDictionary<string, string> Targets(IReadOnlyDictionary<string, string> originals, double factor) =>
        GnomeTargets(originals, factor);

    /// <summary>Pure mapping (unit-tested through Core's math).</summary>
    internal static Dictionary<string, string> GnomeTargets(IReadOnlyDictionary<string, string> originals, double factor)
    {
        var targets = new Dictionary<string, string>();
        PointerSpeedMath.TryParse(originals.GetValueOrDefault(MouseSpeed), out double mouse);
        if (originals.GetValueOrDefault(MouseProfile) == "flat")
        {
            targets[MouseSpeed] = PointerSpeedMath.Format(PointerSpeedMath.FlatSpeed(mouse, factor));
        }
        else
        {
            targets[MouseProfile] = "flat";
            targets[MouseSpeed] = PointerSpeedMath.Format(PointerSpeedMath.FlatSpeed(0.0, factor));
        }
        PointerSpeedMath.TryParse(originals.GetValueOrDefault(TouchpadSpeed), out double touchpad);
        targets[TouchpadSpeed] = PointerSpeedMath.Format(originals.GetValueOrDefault(TouchpadProfile) == "flat"
            ? PointerSpeedMath.FlatSpeed(touchpad, factor)
            : PointerSpeedMath.TouchpadAdaptiveSpeed(touchpad, factor));
        return targets;
    }

    private static (string Schema, string Name) Split(string key)
    {
        int dot = key.IndexOf('.');
        return (key[..dot] == "mouse" ? Mouse : Touchpad, key[(dot + 1)..]);
    }

    /// <summary>Runs gsettings; stdout, or null on any failure.</summary>
    private static string? Run(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("gsettings")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string a in args)
            {
                psi.ArgumentList.Add(a);
            }
            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }
            var stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(); } catch (Exception) { }
                return null;
            }
            return process.ExitCode == 0 ? stdout.Result.Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
