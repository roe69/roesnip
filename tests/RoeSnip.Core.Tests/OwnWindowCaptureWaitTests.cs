using RoeSnip.Core.Capture;
using Xunit;

namespace RoeSnip.Core.Tests;

public class OwnWindowCaptureWaitTests
{
    private static MonitorInfo Monitor(int index, int left, int top, int width, int height) =>
        new(index, $"DP-{index}", $"k{index}", RectPhysical.FromSize(left, top, width, height),
            96, 96, 1.0, false, 80, 80, index == 0);

    private static readonly MonitorInfo[] Monitors =
    {
        Monitor(0, 0, 0, 1920, 1080),
        Monitor(1, 1920, 0, 2560, 1440),
        Monitor(2, -1280, 0, 1280, 1024),
    };

    [Fact]
    public void A_window_inside_one_monitor_selects_only_it()
    {
        var hit = OwnWindowCaptureWait.MonitorsUnder(new[] { RectPhysical.FromSize(2000, 100, 360, 84) }, Monitors);
        Assert.Equal(new[] { 1 }, hit.Select(m => m.Index));
    }

    [Fact]
    public void A_window_across_an_edge_selects_both_monitors()
    {
        var hit = OwnWindowCaptureWait.MonitorsUnder(new[] { RectPhysical.FromSize(1800, 100, 360, 84) }, Monitors);
        Assert.Equal(new[] { 0, 1 }, hit.Select(m => m.Index));
    }

    [Fact]
    public void Touching_edges_do_not_count_and_no_window_selects_nothing()
    {
        Assert.Empty(OwnWindowCaptureWait.MonitorsUnder(new[] { RectPhysical.FromSize(-1280, 1024, 100, 50) }, Monitors));
        Assert.Empty(OwnWindowCaptureWait.MonitorsUnder(Array.Empty<RectPhysical>(), Monitors));
    }

    [Fact]
    public void Several_windows_select_each_monitor_once()
    {
        var hit = OwnWindowCaptureWait.MonitorsUnder(new[]
        {
            RectPhysical.FromSize(10, 10, 100, 100),
            RectPhysical.FromSize(20, 20, 100, 100),
            RectPhysical.FromSize(-200, 10, 100, 100),
        }, Monitors);
        Assert.Equal(new[] { 0, 2 }, hit.Select(m => m.Index));
    }

    [Fact]
    public void A_frame_is_clean_only_a_full_frame_after_the_unmap()
    {
        long unmapped = 5_000_000_000;
        long notBefore = OwnWindowCaptureWait.NotBeforeNs(unmapped);
        Assert.False(OwnWindowCaptureWait.IsClean(unmapped + 1_000_000, notBefore));
        Assert.True(OwnWindowCaptureWait.IsClean(unmapped + OwnWindowCaptureWait.PaintMarginNs, notBefore));
    }
}
