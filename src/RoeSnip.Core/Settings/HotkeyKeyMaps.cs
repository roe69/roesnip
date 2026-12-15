namespace RoeSnip.Core.Settings;

/// <summary>Translates the settings' Windows MOD_*/virtual-key hotkey into each OS's native
/// grab: Carbon key codes and modifiers (macOS RegisterEventHotKey), X11 keysyms and modifier
/// masks (XGrabKey) and Qt key combinations (KDE kglobalaccel). Covers the keys the Settings
/// capture can produce; null means the key has no native equivalent.</summary>
public static class HotkeyKeyMaps
{
    // ---- macOS (Carbon HIToolbox Events.h) ----

    public const uint CarbonCmdKey = 0x0100, CarbonShiftKey = 0x0200, CarbonOptionKey = 0x0800, CarbonControlKey = 0x1000;

    private static readonly Dictionary<char, uint> MacLetterOrDigit = new()
    {
        ['A'] = 0x00, ['S'] = 0x01, ['D'] = 0x02, ['F'] = 0x03, ['H'] = 0x04, ['G'] = 0x05, ['Z'] = 0x06,
        ['X'] = 0x07, ['C'] = 0x08, ['V'] = 0x09, ['B'] = 0x0B, ['Q'] = 0x0C, ['W'] = 0x0D, ['E'] = 0x0E,
        ['R'] = 0x0F, ['Y'] = 0x10, ['T'] = 0x11, ['1'] = 0x12, ['2'] = 0x13, ['3'] = 0x14, ['4'] = 0x15,
        ['6'] = 0x16, ['5'] = 0x17, ['9'] = 0x19, ['7'] = 0x1A, ['8'] = 0x1C, ['0'] = 0x1D, ['O'] = 0x1F,
        ['U'] = 0x20, ['I'] = 0x22, ['P'] = 0x23, ['L'] = 0x25, ['J'] = 0x26, ['K'] = 0x28, ['N'] = 0x2D,
        ['M'] = 0x2E,
    };

    private static readonly uint[] MacKeypadDigits = { 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5B, 0x5C };

    private static readonly uint[] MacFunctionKeys =
    {
        0x7A, 0x78, 0x63, 0x76, 0x60, 0x61, 0x62, 0x64, 0x65, 0x6D, 0x67, 0x6F, // F1-F12
        0x69, 0x6B, 0x71, 0x6A, 0x40, 0x4F, 0x50, 0x5A,                         // F13-F20
    };

    /// <summary>Carbon virtual key code. A PC keyboard's PrintScreen, ScrollLock and Pause reach a
    /// Mac as F13, F14 and F15.</summary>
    public static uint? ToMacKeyCode(uint vk) => vk switch
    {
        HotkeyDefaults.VkSnapshot => 0x69,
        0x13 => 0x71, // Pause -> F15
        0x20 => 0x31,
        0x21 => 0x74,
        0x22 => 0x79,
        0x23 => 0x77,
        0x24 => 0x73,
        0x25 => 0x7B,
        0x26 => 0x7E,
        0x27 => 0x7C,
        0x28 => 0x7D,
        0x2D => 0x72, // Insert -> Help
        0x2E => 0x75, // forward delete
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => MacLetterOrDigit[(char)vk],
        >= 0x60 and <= 0x69 => MacKeypadDigits[vk - 0x60],
        >= 0x70 and <= 0x83 => MacFunctionKeys[vk - 0x70],
        _ => null,
    };

    /// <summary>Carbon modifier mask; the settings' Win flag is Cmd on a Mac.</summary>
    public static uint ToMacModifiers(uint modifiers)
    {
        uint result = 0;
        if ((modifiers & HotkeyDefaults.ModWin) != 0) result |= CarbonCmdKey;
        if ((modifiers & HotkeyDefaults.ModShift) != 0) result |= CarbonShiftKey;
        if ((modifiers & HotkeyDefaults.ModAlt) != 0) result |= CarbonOptionKey;
        if ((modifiers & HotkeyDefaults.ModControl) != 0) result |= CarbonControlKey;
        return result;
    }

    // ---- X11 (keysymdef.h, X.h) ----

    public const uint X11ShiftMask = 1 << 0, X11LockMask = 1 << 1, X11ControlMask = 1 << 2,
        X11Mod1Mask = 1 << 3, X11Mod2Mask = 1 << 4, X11Mod4Mask = 1 << 6;

    /// <summary>Lock modifiers a grab must also cover so CapsLock or NumLock being on does not
    /// stop the hotkey (NumLock is Mod2 on stock X servers).</summary>
    public static readonly uint[] X11LockVariants = { 0, X11LockMask, X11Mod2Mask, X11LockMask | X11Mod2Mask };

    public static uint? ToX11Keysym(uint vk) => vk switch
    {
        HotkeyDefaults.VkSnapshot => 0xFF61,
        0x13 => 0xFF13,
        0x20 => 0x20,
        0x21 => 0xFF55,
        0x22 => 0xFF56,
        0x23 => 0xFF57,
        0x24 => 0xFF50,
        0x25 => 0xFF51,
        0x26 => 0xFF52,
        0x27 => 0xFF53,
        0x28 => 0xFF54,
        0x2D => 0xFF63,
        0x2E => 0xFFFF,
        >= 0x30 and <= 0x39 => vk,
        >= 0x41 and <= 0x5A => vk + 0x20, // lowercase keysym
        >= 0x60 and <= 0x69 => 0xFFB0 + (vk - 0x60),
        >= 0x70 and <= 0x87 => 0xFFBE + (vk - 0x70),
        _ => null,
    };

    /// <summary>X11 modifier mask: Alt is Mod1, Super (the Win flag) is Mod4.</summary>
    public static uint ToX11Modifiers(uint modifiers)
    {
        uint result = 0;
        if ((modifiers & HotkeyDefaults.ModShift) != 0) result |= X11ShiftMask;
        if ((modifiers & HotkeyDefaults.ModControl) != 0) result |= X11ControlMask;
        if ((modifiers & HotkeyDefaults.ModAlt) != 0) result |= X11Mod1Mask;
        if ((modifiers & HotkeyDefaults.ModWin) != 0) result |= X11Mod4Mask;
        return result;
    }

    // ---- Qt (Qt::Key, Qt::KeyboardModifier) ----

    public const int QtShift = 0x02000000, QtControl = 0x04000000, QtAlt = 0x08000000,
        QtMeta = 0x10000000, QtKeypad = 0x20000000;

    /// <summary>One combined Qt key (key | modifiers) as kglobalaccel stores it.</summary>
    public static int? ToQtKey(uint modifiers, uint vk)
    {
        int? key = vk switch
        {
            HotkeyDefaults.VkSnapshot => 0x01000009,
            0x13 => 0x01000008,
            0x20 => 0x20,
            0x21 => 0x01000016,
            0x22 => 0x01000017,
            0x23 => 0x01000011,
            0x24 => 0x01000010,
            0x25 => 0x01000012,
            0x26 => 0x01000013,
            0x27 => 0x01000014,
            0x28 => 0x01000015,
            0x2D => 0x01000006,
            0x2E => 0x01000007,
            >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => (int)vk,
            >= 0x60 and <= 0x69 => (int)(0x30 + vk - 0x60) | QtKeypad,
            >= 0x70 and <= 0x87 => (int)(0x01000030 + vk - 0x70),
            _ => null,
        };
        if (key is null)
        {
            return null;
        }

        int result = key.Value;
        if ((modifiers & HotkeyDefaults.ModShift) != 0) result |= QtShift;
        if ((modifiers & HotkeyDefaults.ModControl) != 0) result |= QtControl;
        if ((modifiers & HotkeyDefaults.ModAlt) != 0) result |= QtAlt;
        if ((modifiers & HotkeyDefaults.ModWin) != 0) result |= QtMeta;
        return result;
    }
}
