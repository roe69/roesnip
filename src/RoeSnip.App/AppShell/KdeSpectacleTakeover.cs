using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.App.AppShell;

/// <summary>KDE's analogue of <see cref="GnomePrintScreenTakeover"/>: Spectacle holds Print (and
/// Shift/Meta+Print) through kglobalaccel, so neither the portal nor an X11 grab gets them. Unless
/// <see cref="RoeSnipSettings.TakeOverSystemPrintScreen"/> is off, removes only the hotkey from the
/// Spectacle actions that hold it (originals in <see cref="RoeSnipSettings.KdeShortcutBackup"/>),
/// restores them when the hotkey moves off or the setting is turned off.</summary>
public sealed class KdeSpectacleTakeover
{
    public const string Component = "org.kde.spectacle.desktop";

    public static readonly string[] Actions =
    {
        "_launch", "RectangularRegionScreenShot", "FullScreenScreenShot", "ActiveWindowScreenShot",
        "CurrentMonitorScreenShot", "WindowUnderCursorScreenShot", "OpenWithoutScreenshot",
        "RecordRegion", "RecordScreen", "RecordWindow",
    };

    private readonly Func<string, int[]?> _read;
    private readonly Func<string, int[], bool> _write;

    /// <param name="read">An action's keys (combined Qt keys); null when kglobalaccel cannot be asked.</param>
    /// <param name="write">Sets an action's keys; false on failure.</param>
    public KdeSpectacleTakeover(Func<string, int[]?> read, Func<string, int[], bool> write)
    {
        _read = read;
        _write = write;
    }

    public static bool IsKdeSession() =>
        (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "")
            .Split(':').Any(d => string.Equals(d, "KDE", StringComparison.OrdinalIgnoreCase));

    public static string FormatKeys(IEnumerable<int> keys) =>
        string.Join(",", keys.Select(k => k.ToString(CultureInfo.InvariantCulture)));

    public static int[] ParseKeys(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) ? k : 0)
            .Where(k => k != 0)
            .ToArray();

    public RoeSnipSettings Apply(RoeSnipSettings settings, RoeSnipSettings? previous, Action<RoeSnipSettings> save)
    {
        try
        {
            var updated = settings;
            if (settings.TakeOverSystemPrintScreen)
            {
                if (previous is { TakeOverSystemPrintScreen: false }
                    && updated.HotkeyVirtualKey == HotkeyManager.VkSnapshot
                    && updated.HotkeyModifiers == HotkeyManager.ModControl)
                {
                    updated = updated with { HotkeyModifiers = 0 };
                }

                int? hotkey = HotkeyKeyMaps.ToQtKey(updated.HotkeyModifiers, updated.HotkeyVirtualKey);
                updated = Restore(updated, updated.KdeShortcutBackup
                    .Where(kv => hotkey is null || !ParseKeys(kv.Value).Contains(hotkey.Value))
                    .Select(kv => kv.Key).ToList());
                if (hotkey is int key)
                {
                    updated = TakeOver(updated, key);
                }
            }
            else
            {
                updated = Restore(updated, updated.KdeShortcutBackup.Keys.ToList());
                if (updated.HotkeyVirtualKey == HotkeyManager.VkSnapshot
                    && updated.HotkeyModifiers != HotkeyManager.ModControl
                    && HotkeyKeyMaps.ToQtKey(updated.HotkeyModifiers, updated.HotkeyVirtualKey) is int key
                    && Actions.Any(a => _read(a)?.Contains(key) == true))
                {
                    FileLog.Write("RoeSnip: PrintScreen takeover is off and Spectacle holds the hotkey; RoeSnip uses Ctrl+PrintScreen.");
                    updated = updated with { HotkeyModifiers = HotkeyManager.ModControl };
                }
            }

            if (!ReferenceEquals(updated, settings))
            {
                try
                {
                    save(updated);
                }
                catch (Exception ex)
                {
                    FileLog.Write($"RoeSnip: failed to persist the KDE shortcut takeover: {ex.Message}");
                }
            }
            return updated;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: KDE shortcut takeover failed, leaving Spectacle's shortcuts: {ex.Message}");
            return settings;
        }
    }

    private RoeSnipSettings TakeOver(RoeSnipSettings settings, int hotkey)
    {
        Dictionary<string, string>? backup = null;
        foreach (string action in Actions)
        {
            if (_read(action) is not { } keys || !keys.Contains(hotkey))
            {
                continue;
            }

            if (!_write(action, keys.Where(k => k != hotkey).ToArray()))
            {
                FileLog.Write($"RoeSnip: KDE Spectacle {action} could not be changed; the hotkey stays with Spectacle.");
                continue;
            }

            backup ??= new Dictionary<string, string>(settings.KdeShortcutBackup);
            backup.TryAdd(action, FormatKeys(keys)); // keep the oldest original across re-takes
            FileLog.Write($"RoeSnip: KDE Spectacle {action} cleared (was {FormatKeys(keys)}) so the hotkey reaches RoeSnip.");
        }

        return backup is null ? settings : settings with { KdeShortcutBackup = backup };
    }

    private RoeSnipSettings Restore(RoeSnipSettings settings, IReadOnlyCollection<string> actions)
    {
        if (actions.Count == 0)
        {
            return settings;
        }

        var backup = new Dictionary<string, string>(settings.KdeShortcutBackup);
        foreach (string action in actions)
        {
            if (!backup.TryGetValue(action, out string? value))
            {
                continue;
            }

            if (!_write(action, ParseKeys(value)))
            {
                FileLog.Write($"RoeSnip: KDE Spectacle {action} could not be restored to {value}.");
                continue;
            }

            backup.Remove(action);
            FileLog.Write($"RoeSnip: KDE Spectacle {action} restored to {value}.");
        }

        return backup.Count == settings.KdeShortcutBackup.Count ? settings : settings with { KdeShortcutBackup = backup };
    }
}
