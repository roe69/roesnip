using RoeSnip.Core.Notifications;
using Xunit;

namespace RoeSnip.Core.Tests;

public class TrayDoubleClickTests
{
    [Fact]
    public void SecondClickInsideWindow()
    {
        var gate = new TrayDoubleClick(500);
        Assert.False(gate.Click(1000));
        Assert.True(gate.Click(1400));
        Assert.False(gate.Click(1600)); // the pair was consumed
        Assert.False(gate.Click(2200)); // too late after 1600
        Assert.True(gate.Click(2300));
    }
}
