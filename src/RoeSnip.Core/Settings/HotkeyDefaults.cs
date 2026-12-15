namespace RoeSnip.Core.Settings;

/// <summary>The capture hotkey a fresh install starts with, in the settings' MOD_*/virtual-key
/// shape. Mac keyboards have no PrintScreen key, so macOS starts on Cmd+Shift+2 (stored as the Win
/// flag, which is Cmd there; free in stock macOS, next to the system's Cmd+Shift+3/4/5).
/// A settings file that already names a hotkey keeps it.</summary>
public static class HotkeyDefaults
{
    public const uint ModAlt = 0x0001, ModControl = 0x0002, ModShift = 0x0004, ModWin = 0x0008;
    public const uint VkSnapshot = 0x2C;
    public const uint Vk2 = 0x32;

    public static uint Modifiers => ModifiersFor(OperatingSystem.IsMacOS());

    public static uint VirtualKey => VirtualKeyFor(OperatingSystem.IsMacOS());

    public static uint ModifiersFor(bool macOS) => macOS ? ModWin | ModShift : 0;

    public static uint VirtualKeyFor(bool macOS) => macOS ? Vk2 : VkSnapshot;
}
