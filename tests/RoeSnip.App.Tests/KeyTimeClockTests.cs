using RoeSnip.App.AppShell;
using Xunit;

namespace RoeSnip.App.Tests;

public class KeyTimeClockTests
{
    private const long Ns = 1_000_000_000; // Stopwatch ticks per second on Linux

    [Fact]
    public void ToTicks_ScalesMicrosecondsToTicks()
    {
        Assert.Equal(5_000_000_000_000L, KeyTimeClock.ToTicks(5_000_000_000UL, Ns));
        Assert.Equal(0, KeyTimeClock.ToTicks(0, Ns));
    }

    [Fact]
    public void ElapsedMs_IsTheGapBetweenKeyAndNow()
    {
        long key = KeyTimeClock.ToTicks(10_000_000UL, Ns);
        long now = key + 21_500_000; // 21.5 ms later
        Assert.Equal(21.5, KeyTimeClock.ElapsedMs(key, now, Ns)!.Value, 3);
    }

    [Fact]
    public void ElapsedMs_UnknownOrFutureKeyIsNull()
    {
        Assert.Null(KeyTimeClock.ElapsedMs(0, 100, Ns));
        Assert.Null(KeyTimeClock.ElapsedMs(200, 100, Ns));
        Assert.Null(KeyTimeClock.ElapsedMs(100, 200, 0));
    }

    [Fact]
    public void Mark_ZeroClears()
    {
        KeyTimeClock.Mark(0);
        Assert.Null(KeyTimeClock.ElapsedMs());
    }
}
