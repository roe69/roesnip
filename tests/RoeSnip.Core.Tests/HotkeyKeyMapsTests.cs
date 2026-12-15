using RoeSnip.Core.Settings;
using Xunit;

namespace RoeSnip.Core.Tests;

public class HotkeyKeyMapsTests
{
    [Fact]
    public void Defaults_PrintScreenExceptMac()
    {
        Assert.Equal((0u, 0x2Cu), (HotkeyDefaults.ModifiersFor(false), HotkeyDefaults.VirtualKeyFor(false)));
        Assert.Equal((HotkeyDefaults.ModWin | HotkeyDefaults.ModShift, 0x32u),
            (HotkeyDefaults.ModifiersFor(true), HotkeyDefaults.VirtualKeyFor(true)));
    }

    [Fact]
    public void SavedHotkey_IsKept()
    {
        var saved = new RoeSnipSettings { HotkeyModifiers = HotkeyDefaults.ModControl, HotkeyVirtualKey = 0x2C };
        Assert.Equal(HotkeyDefaults.ModControl, saved.HotkeyModifiers);
        Assert.Equal(0x2Cu, saved.HotkeyVirtualKey);
    }

    [Theory]
    [InlineData(0x2Cu, 0x69u)] // PrintScreen -> F13
    [InlineData(0x32u, 0x13u)] // 2
    [InlineData(0x41u, 0x00u)] // A
    [InlineData(0x5Au, 0x06u)] // Z
    [InlineData(0x70u, 0x7Au)] // F1
    [InlineData(0x7Bu, 0x6Fu)] // F12
    [InlineData(0x83u, 0x5Au)] // F20
    [InlineData(0x65u, 0x57u)] // keypad 5
    [InlineData(0x20u, 0x31u)] // space
    public void MacKeyCodes(uint vk, uint expected) => Assert.Equal(expected, HotkeyKeyMaps.ToMacKeyCode(vk));

    [Fact]
    public void MacKeyCodes_EveryLetterAndDigitIsMapped()
    {
        for (uint vk = 0x30; vk <= 0x39; vk++) Assert.NotNull(HotkeyKeyMaps.ToMacKeyCode(vk));
        for (uint vk = 0x41; vk <= 0x5A; vk++) Assert.NotNull(HotkeyKeyMaps.ToMacKeyCode(vk));
        Assert.Null(HotkeyKeyMaps.ToMacKeyCode(0x84)); // F21: no Mac key
    }

    [Fact]
    public void MacModifiers_WinIsCmd() =>
        Assert.Equal(HotkeyKeyMaps.CarbonCmdKey | HotkeyKeyMaps.CarbonShiftKey,
            HotkeyKeyMaps.ToMacModifiers(HotkeyDefaults.ModWin | HotkeyDefaults.ModShift));

    [Theory]
    [InlineData(0x2Cu, 0xFF61u)]
    [InlineData(0x41u, 0x61u)]
    [InlineData(0x35u, 0x35u)]
    [InlineData(0x70u, 0xFFBEu)]
    [InlineData(0x87u, 0xFFD5u)]
    [InlineData(0x60u, 0xFFB0u)]
    public void X11Keysyms(uint vk, uint expected) => Assert.Equal(expected, HotkeyKeyMaps.ToX11Keysym(vk));

    [Fact]
    public void X11Modifiers() =>
        Assert.Equal(HotkeyKeyMaps.X11ControlMask | HotkeyKeyMaps.X11Mod1Mask | HotkeyKeyMaps.X11Mod4Mask | HotkeyKeyMaps.X11ShiftMask,
            HotkeyKeyMaps.ToX11Modifiers(HotkeyDefaults.ModControl | HotkeyDefaults.ModAlt | HotkeyDefaults.ModWin | HotkeyDefaults.ModShift));

    [Fact]
    public void X11LockVariants_CoverCapsAndNumLock() =>
        Assert.Equal(new uint[] { 0, 2, 16, 18 }, HotkeyKeyMaps.X11LockVariants);

    [Theory]
    [InlineData(0u, 0x2Cu, 0x01000009)]
    [InlineData(HotkeyDefaults.ModShift, 0x2Cu, 0x03000009)]
    [InlineData(HotkeyDefaults.ModWin, 0x2Cu, 0x11000009)]
    [InlineData(HotkeyDefaults.ModControl, 0x41u, 0x04000041)]
    [InlineData(0u, 0x70u, 0x01000030)]
    [InlineData(0u, 0x63u, 0x20000033)]
    public void QtKeys(uint modifiers, uint vk, int expected) => Assert.Equal(expected, HotkeyKeyMaps.ToQtKey(modifiers, vk));
}
