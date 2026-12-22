using Avalonia;
using RoeSnip.App.AppShell;
using Xunit;

namespace RoeSnip.App.Tests;

public class ScreenWorkAreasTests
{
    [Theory]
    // Work area around all three monitors, panel at the bottom of the one at 1440,1440.
    [InlineData(1440, 1440, 2560, 1440, 1440, 1440, 2560, 1396)]
    [InlineData(0, 0, 1440, 2560, 0, 0, 1440, 2560)]
    [InlineData(1440, 0, 2560, 1440, 1440, 0, 2560, 1440)]
    // Outside the work area: the whole monitor.
    [InlineData(5000, 0, 1920, 1080, 5000, 0, 1920, 1080)]
    public void ForScreen_IsThePartOfTheDesktopWorkAreaOnTheMonitor(
        int x, int y, int w, int h, int ex, int ey, int ew, int eh)
    {
        var desktop = new PixelRect(0, 0, 4000, 2836);

        Assert.Equal(new PixelRect(ex, ey, ew, eh), ScreenWorkAreas.ForScreen(new PixelRect(x, y, w, h), desktop));
    }
}
