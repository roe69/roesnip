using Avalonia.Input;
using RoeSnip.App.Overlay;
using Xunit;

namespace RoeSnip.App.Tests;

/// <summary>The virtual-key map the Windows session keyboard hook uses to hand a key press to the
/// overlay's own key handling.</summary>
public class OverlayVirtualKeysTests
{
    [Theory]
    [InlineData(0x1Bu, Key.Escape)]
    [InlineData(0x0Du, Key.Enter)]
    [InlineData(0x08u, Key.Back)]
    [InlineData(0x2Eu, Key.Delete)]
    [InlineData(0x25u, Key.Left)]
    [InlineData(0x28u, Key.Down)]
    [InlineData(0x41u, Key.A)]
    [InlineData(0x5Au, Key.Z)]
    [InlineData(0x30u, Key.D0)]
    [InlineData(0x39u, Key.D9)]
    [InlineData(0x60u, Key.NumPad0)]
    [InlineData(0x70u, Key.F1)]
    [InlineData(0x87u, Key.F24)]
    public void MapsOverlayKeys(uint vk, Key expected)
    {
        Assert.Equal(expected, OverlayVirtualKeys.ToKey(vk));
    }

    [Theory]
    [InlineData(0x10u)] // Shift alone
    [InlineData(0x5Bu)] // left Windows key
    [InlineData(0xFFu)]
    public void UnmappedKeysAreNull(uint vk)
    {
        Assert.Null(OverlayVirtualKeys.ToKey(vk));
    }
}
