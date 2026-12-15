using System;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.App.AppShell;

/// <summary>The system screenshot key takeover on every OS, with no prompt (owner rule):
/// Windows Snipping Tool's PrintScreen (<see cref="SnippingToolTakeover"/>), GNOME
/// (<see cref="GnomePrintScreenTakeover"/>), KDE (<see cref="KdeSpectacleTakeover"/>), macOS
/// (<see cref="MacScreenshotKeyTakeover"/>). Call before HotkeyManager.Register (startup with no
/// previous settings, and every Settings save); persists what it changed.</summary>
public static class SystemScreenshotKeyTakeover
{
    public static RoeSnipSettings Apply(RoeSnipSettings settings, RoeSnipSettings? previous)
    {
        if (OperatingSystem.IsWindows())
        {
            return ApplyWindows(settings, previous);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacScreenshotKeyTakeover().Apply(settings, SettingsStore.Save);
        }

        if (GnomePrintScreenTakeover.IsGnomeSession())
        {
            return GnomePrintScreenTakeover.ApplyTakeover(settings, previous);
        }

#if LINUX_BACKEND
        if (OperatingSystem.IsLinux() && KdeSpectacleTakeover.IsKdeSession())
        {
            using var accel = RoeSnip.Platform.Linux.KdeGlobalAccel.TryOpen(out string why);
            if (accel is null)
            {
                FileLog.Write($"RoeSnip: kglobalaccel not reachable ({why}); leaving Spectacle's shortcuts.");
                return settings;
            }

            return new KdeSpectacleTakeover(
                    action => accel.Read(KdeSpectacleTakeover.Component, action),
                    (action, keys) => accel.Write(KdeSpectacleTakeover.Component, action, keys))
                .Apply(settings, previous, SettingsStore.Save);
        }
#endif

        return settings;
    }

    private static RoeSnipSettings ApplyWindows(RoeSnipSettings settings, RoeSnipSettings? previous)
    {
        if (!OperatingSystem.IsWindows())
        {
            return settings;
        }

        try
        {
            var result = SnippingToolTakeover.Apply(
                settings.TakeOverSystemPrintScreen, previous?.TakeOverSystemPrintScreen,
                settings.HotkeyModifiers, settings.HotkeyVirtualKey, settings.PrintScreenSnippingBackup,
                new WindowsPrintScreenSnippingValue());
            if (!result.ChangedFrom(settings.HotkeyModifiers, settings.PrintScreenSnippingBackup))
            {
                return settings;
            }

            var updated = settings with { HotkeyModifiers = result.Modifiers, PrintScreenSnippingBackup = result.Backup };
            try
            {
                SettingsStore.Save(updated);
            }
            catch (Exception ex)
            {
                FileLog.Write($"RoeSnip: failed to persist the Snipping Tool takeover: {ex.Message}");
            }
            return updated;
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: Snipping Tool PrintScreen takeover failed, leaving Windows' setting: {ex.Message}");
            return settings;
        }
    }
}
