using System;
using Avalonia.Threading;
using RoeSnip.Core.Diagnostics;
using RoeSnip.Core.Settings;
using SharpHook.Data;

namespace RoeSnip.App.AppShell;

/// <summary>Global capture hotkey. The settings' HotkeyModifiers/HotkeyVirtualKey keep their
/// Windows VK/MOD_* shapes; each OS claims the combination so the focused app never sees the key,
/// like the WPF app's RegisterHotKey: Windows RegisterHotKey, macOS Carbon RegisterEventHotKey (no
/// Accessibility or Input Monitoring permission needed), X11 XGrabKey. A refused registration
/// (another app owns the combination) leaves <see cref="IsRegistered"/> false. On Wayland
/// <c>LinuxGlobalShortcuts</c> binds the hotkey through the GlobalShortcuts portal, or a GNOME
/// custom keybinding running <c>RoeSnip capture</c>; those own the key themselves.
///
/// Prompt-free: the system screenshot key takeover runs in TrayApp before <see cref="Register"/>.</summary>
public sealed class HotkeyManager : IDisposable
{
    public const uint ModAlt = 0x0001, ModControl = 0x0002, ModShift = 0x0004, ModWin = 0x0008;
    public const uint VkSnapshot = 0x2C;

    private readonly Action _onHotkey;
    private readonly object _gate = new();

    private IGlobalHotkey? _native;
    private bool _nativeCreated;
    private bool _registered;
    private volatile bool _armed;
    private volatile bool _unavailableOnWayland;
    private uint _modifiers;
    private uint _vk;
#if LINUX_BACKEND
    private LinuxGlobalShortcuts? _wayland;
    private bool _waylandStarted;
#endif

    public HotkeyManager(Action onHotkey)
    {
        _onHotkey = onHotkey;
    }

    /// <summary>The OS accepted the grab (or a Wayland shortcut is active) and it is armed. Not
    /// proof of delivery: a game in exclusive fullscreen or a low-level hook can still take the key.</summary>
    public bool IsRegistered => _armed && (_registered || IsWaylandShortcutActive);

    /// <summary>True on a Wayland session where no shortcut reaches RoeSnip (no GlobalShortcuts
    /// portal, no GNOME fallback, or the bind was refused). TrayApp reads this to decide whether to
    /// show the one-time Wayland notice and SettingsWindow whether to show its caption.</summary>
    public bool IsUnavailableOnWayland => _unavailableOnWayland;

    /// <summary>Raised (on any thread) when <see cref="IsUnavailableOnWayland"/> or
    /// <see cref="WaylandHotkeyStatus"/> changes after startup (a portal bind answered later).</summary>
    public event Action? WaylandStatusChanged;

    private bool IsWaylandShortcutActive
    {
        get
        {
#if LINUX_BACKEND
            return _wayland?.IsActive == true;
#else
            return false;
#endif
        }
    }

    /// <summary>Text for the Wayland toast / Settings caption; null when not on Wayland.</summary>
    public string? WaylandHotkeyStatus
    {
        get
        {
#if LINUX_BACKEND
            if (_wayland is { IsActive: true } w)
            {
                string combo = w.TriggerDescription ?? HotkeyDisplayFormat.DescribeHotkey(_modifiers, _vk);
                return w.Kind switch
                {
                    LinuxGlobalShortcuts.Mechanism.Portal =>
                        $"The capture hotkey ({combo}) is registered with your desktop's global shortcuts. " +
                        "You can change it in your desktop's keyboard settings.",
                    LinuxGlobalShortcuts.Mechanism.UserShortcut =>
                        $"Your desktop shortcut ({combo}) runs `RoeSnip capture`.",
                    _ => $"The capture hotkey ({combo}) is a GNOME custom shortcut (Settings > Keyboard > Custom Shortcuts).",
                };
            }
#endif
            return _unavailableOnWayland
                ? "Global hotkeys aren't available on this Wayland desktop. Bind a keyboard shortcut to " +
                  "`RoeSnip capture` in your desktop settings instead."
                : null;
        }
    }

    /// <summary>(Re)arms the hotkey from the given settings (takeover already applied). Called
    /// once at startup and again after SettingsWindow saves a hotkey change or ends a key capture.</summary>
    public void Register(RoeSnipSettings settings)
    {
        // Carbon hotkeys are main-thread only; hop before taking the gate.
        if (OperatingSystem.IsMacOS() && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Invoke(() => Register(settings));
            return;
        }

        lock (_gate)
        {
            _armed = false;
            _modifiers = settings.HotkeyModifiers;
            _vk = settings.HotkeyVirtualKey;

            if (VirtualKeyToKeyCode(settings.HotkeyVirtualKey) is null)
            {
                FileLog.Write(
                    $"RoeSnip: hotkey virtual key 0x{settings.HotkeyVirtualKey:X} is not supported; " +
                    "no hotkey is active. Pick a different key in Settings.");
                return;
            }

#if LINUX_BACKEND
            if (OperatingSystem.IsLinux() && IsWaylandSession())
            {
                RegisterWayland();
                return;
            }
#endif

            var native = EnsureNative();
            _registered = native?.Register(_modifiers, _vk) == true;
            _armed = _registered;
        }
    }

    /// <summary>Releases the OS grab while Settings captures a new combination, so the key
    /// reaches that window; <see cref="Register"/> takes it back.</summary>
    public void Unregister()
    {
        if (OperatingSystem.IsMacOS() && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Invoke(Unregister);
            return;
        }

        lock (_gate)
        {
            _armed = false;
            if (_registered)
            {
                _native?.Unregister();
                _registered = false;
            }
        }
    }

    // P8 audit fix: some compositors leave XDG_SESSION_TYPE unset/wrong but always set
    // WAYLAND_DISPLAY on a Wayland session - treat either signal as Wayland.
    private static bool IsWaylandSession() =>
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

    /// <summary>Called under _gate. The backend is made once; a failure to make it is final.</summary>
    private IGlobalHotkey? EnsureNative()
    {
        if (_nativeCreated)
        {
            return _native;
        }

        _nativeCreated = true;
        Action pressed = () =>
        {
            if (_armed)
            {
                _onHotkey();
            }
        };
        try
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                _native = new RoeSnip.Platform.Windows.Win32GlobalHotkey(pressed);
            }
#endif
#if MACOS_BACKEND
            if (OperatingSystem.IsMacOS())
            {
                _native = new RoeSnip.Platform.MacOS.CarbonGlobalHotkey(pressed);
            }
#endif
#if LINUX_BACKEND
            if (OperatingSystem.IsLinux())
            {
                _native = RoeSnip.Platform.Linux.X11GlobalHotkey.TryCreate(pressed);
            }
#endif
        }
        catch (Exception ex)
        {
            FileLog.Write($"RoeSnip: the global hotkey could not be set up: {ex.Message}");
            _native = null;
        }

        if (_native is null)
        {
            FileLog.Write("RoeSnip: no global hotkey on this system; capture from the tray menu or `RoeSnip capture`.");
        }
        return _native;
    }

#if LINUX_BACKEND
    /// <summary>Called under _gate. The first call picks the mechanism (bounded portal probe);
    /// later calls re-bind it to the current combination. Activations are dropped while
    /// unarmed (Settings capturing a new combination), like the native path.</summary>
    private void RegisterWayland()
    {
        if (!_waylandStarted)
        {
            _waylandStarted = true;
            var shortcuts = new LinuxGlobalShortcuts(() =>
            {
                if (_armed)
                {
                    _onHotkey();
                }
            });
            if (shortcuts.Start())
            {
                shortcuts.StatusChanged += OnWaylandStatusChanged;
                _wayland = shortcuts;
            }
            else
            {
                shortcuts.Dispose();
                FileLog.Write(
                    "RoeSnip: global hotkeys are not available on this Wayland desktop (no GlobalShortcuts portal). " +
                    "Bind a desktop-environment keyboard shortcut to `RoeSnip capture` instead.");
            }
        }

        if (_wayland is null)
        {
            _unavailableOnWayland = true;
            return;
        }

        _wayland.Apply(_modifiers, _vk);
        _unavailableOnWayland = !_wayland.IsActive;
        _armed = true;
    }

    private void OnWaylandStatusChanged()
    {
        bool unavailable = _wayland?.IsActive != true;
        if (unavailable != _unavailableOnWayland)
        {
            FileLog.Write($"RoeSnip: Wayland capture hotkey {(unavailable ? "inactive" : "active")}.");
        }

        _unavailableOnWayland = unavailable;
        WaylandStatusChanged?.Invoke();
    }
#endif

    /// <summary>Maps a Windows virtual-key code (the settings' storage shape) to SharpHook's
    /// <see cref="KeyCode"/>, used for key names in Settings and as the set of supported keys
    /// (letters, digits, numpad digits, F1-F24, PrintScreen, navigation keys); anything else
    /// returns null and Register logs it.</summary>
    internal static KeyCode? VirtualKeyToKeyCode(uint vk) => vk switch
    {
        VkSnapshot => KeyCode.VcPrintScreen,
        0x13 => KeyCode.VcPause,
        0x20 => KeyCode.VcSpace,
        0x21 => KeyCode.VcPageUp,
        0x22 => KeyCode.VcPageDown,
        0x23 => KeyCode.VcEnd,
        0x24 => KeyCode.VcHome,
        0x25 => KeyCode.VcLeft,
        0x26 => KeyCode.VcUp,
        0x27 => KeyCode.VcRight,
        0x28 => KeyCode.VcDown,
        0x2D => KeyCode.VcInsert,
        0x2E => KeyCode.VcDelete,
        >= 0x30 and <= 0x39 => ParseNamed("Vc" + (char)vk),          // digits 0-9
        >= 0x41 and <= 0x5A => ParseNamed("Vc" + (char)vk),          // letters A-Z
        >= 0x60 and <= 0x69 => ParseNamed("VcNumPad" + (vk - 0x60)), // numpad 0-9
        >= 0x70 and <= 0x87 => ParseNamed("VcF" + (vk - 0x70 + 1)),  // F1-F24
        _ => null,
    };

    private static KeyCode? ParseNamed(string name)
        => Enum.TryParse<KeyCode>(name, out var keyCode) ? keyCode : null;

    public void Dispose()
    {
        lock (_gate)
        {
            _armed = false;
            _native?.Dispose();
            _native = null;
            _registered = false;
#if LINUX_BACKEND
            _wayland?.Dispose(); // closes the portal session; a GNOME keybinding stays
            _wayland = null;
#endif
        }
    }
}
