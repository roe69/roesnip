using System;
using System.Collections.Generic;
using Avalonia.Input;
using Avalonia.Threading;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;

namespace RoeSnip.App.Overlay;

/// <summary>Windows keyboard focus for an overlay session, as the WPF app: after
/// <see cref="OverlayWindow.ActivateForKeyboard"/> the tiered foreground claim
/// (AppComposition.ClaimForeground), and a session WH_KEYBOARD_LL hook that delivers the overlay
/// keys while no overlay window is the foreground window. The hook swallows only the overlay's
/// fixed keys and its Copy/Upload shortcuts, and posts each to the active window's key handling
/// (never inline in the hook callback). It does not tell injected from real key presses. Typing
/// into a text annotation still needs real focus (WPF's forwarder is not ported). Linux and
/// macOS: the hooks are null and this does nothing (Linux focus is X11Activation inside
/// ActivateForKeyboard).</summary>
internal static class OverlayKeyboardFocus
{
    /// <summary>The foreground claim; true when it is not needed (non-Windows) or won.</summary>
    public static bool Claim(OverlayWindow window, string context)
    {
        if (AppComposition.ClaimForeground is not { } claim || window.TryGetPlatformHandle() is not { } handle)
        {
            return true;
        }
        return claim(handle.Handle, context);
    }

    /// <summary>Installs the session key hook (Windows) or returns null. Dispose it when the
    /// session finishes. UI thread.</summary>
    public static IDisposable? InstallSessionKeys(
        IReadOnlyList<OverlayWindow> windows, Func<OverlayWindow?> activeWindow,
        RoeSnipSettings settings, Func<bool> finished)
    {
        if (AppComposition.InstallSessionKeyHook is not { } install || AppComposition.IsForeground is not { } isForeground)
        {
            return null;
        }
        var hook = install((vk, mods) =>
        {
            if (finished() || activeWindow() is not { } target)
            {
                return false;
            }
            foreach (var window in windows)
            {
                if (window.TryGetPlatformHandle() is { } handle && isForeground(handle.Handle))
                {
                    return false; // an overlay window has the keyboard: Avalonia's own key handling runs
                }
            }
            bool overlayKey = OverlayShortcuts.FixedActionFor(mods, vk) is not null
                || OverlayShortcuts.Matches(settings.CopyShortcutModifiers, settings.CopyShortcutVirtualKey, mods, vk)
                || OverlayShortcuts.Matches(settings.UploadShortcutModifiers, settings.UploadShortcutVirtualKey, mods, vk);
            if (!overlayKey || OverlayVirtualKeys.ToKey(vk) is not Key key)
            {
                return false;
            }
            var modifiers = ToKeyModifiers(mods);
            Dispatcher.UIThread.Post(() =>
            {
                if (!finished())
                {
                    FileLog.Write($"RoeSnip: overlay key {key} delivered by the session hook (the overlay is not the foreground window)");
                    activeWindow()?.ProcessKeyForAutomation(key, modifiers, up: false);
                }
            });
            return true;
        });
        if (hook is not null)
        {
            FileLog.Write("RoeSnip: session keyboard hook installed");
        }
        return hook;
    }

    private static KeyModifiers ToKeyModifiers(uint mods)
    {
        var result = KeyModifiers.None;
        if ((mods & OverlayShortcuts.ModControl) != 0) result |= KeyModifiers.Control;
        if ((mods & OverlayShortcuts.ModShift) != 0) result |= KeyModifiers.Shift;
        if ((mods & OverlayShortcuts.ModAlt) != 0) result |= KeyModifiers.Alt;
        if ((mods & OverlayShortcuts.ModWin) != 0) result |= KeyModifiers.Meta;
        return result;
    }
}

/// <summary>Public for RoeSnip.App.Tests.</summary>
public static class OverlayVirtualKeys
{
    /// <summary>Windows virtual key to Avalonia Key for the keys the overlay acts on (the inverse of
    /// SettingsWindow.MapKeyToVirtualKey's set plus Esc, Enter and Backspace).</summary>
    public static Key? ToKey(uint vk) => vk switch
    {
        0x08 => Key.Back,
        0x0D => Key.Enter,
        0x1B => Key.Escape,
        0x20 => Key.Space,
        0x21 => Key.PageUp,
        0x22 => Key.PageDown,
        0x23 => Key.End,
        0x24 => Key.Home,
        0x25 => Key.Left,
        0x26 => Key.Up,
        0x27 => Key.Right,
        0x28 => Key.Down,
        0x2D => Key.Insert,
        0x2E => Key.Delete,
        >= 0x30 and <= 0x39 => Key.D0 + (int)(vk - 0x30),
        >= 0x41 and <= 0x5A => Key.A + (int)(vk - 0x41),
        >= 0x60 and <= 0x69 => Key.NumPad0 + (int)(vk - 0x60),
        >= 0x70 and <= 0x87 => Key.F1 + (int)(vk - 0x70),
        _ => null,
    };
}
