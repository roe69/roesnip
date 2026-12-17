using RoeSnip.Core.Capture;
using Xunit;

namespace RoeSnip.Core.Tests;

public class ScreenAccessWaitTests
{
    [Fact]
    public void BackgroundNeverWaits()
    {
        Assert.Equal(TimeSpan.Zero, ScreenAccessWait.BoundFor(true));
        Assert.False(ScreenAccessWait.ShouldToast(ScreenAccessWait.BoundFor(true), true));
    }

    [Fact]
    public void UserCaptureWaitsLongerThanTheOldThreeSeconds()
    {
        Assert.True(ScreenAccessWait.BoundFor(false) >= TimeSpan.FromSeconds(10));
        Assert.True(ScreenAccessWait.ShouldToast(ScreenAccessWait.BoundFor(false), false));
    }

    [Fact]
    public void FirstSliceIsTheToastDelayCappedByTheBound()
    {
        Assert.Equal(ScreenAccessWait.ToastAfter, ScreenAccessWait.FirstSlice(TimeSpan.FromSeconds(20)));
        Assert.Equal(TimeSpan.FromMilliseconds(100), ScreenAccessWait.FirstSlice(TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void RestoreRetriesOnceThenGivesUp()
    {
        Assert.Equal(ScreenAccessWait.RestoreStep.Done, ScreenAccessWait.NextRestoreStep(1, true));
        Assert.Equal(ScreenAccessWait.RestoreStep.RetryAfterDelay, ScreenAccessWait.NextRestoreStep(1, false));
        Assert.Equal(ScreenAccessWait.RestoreStep.GiveUp, ScreenAccessWait.NextRestoreStep(2, false));
    }

    [Fact]
    public void ToastIsHiddenOnceBeforeTheFrameRead()
    {
        int hides = 0;
        ScreenAccessWait.HideOwnWindows = () => hides++;
        try
        {
            ScreenAccessWait.BeforeFrameRead(); // no toast went up
            Assert.Equal(0, hides);
            ScreenAccessWait.RaiseWaiting();
            ScreenAccessWait.BeforeFrameRead();
            ScreenAccessWait.BeforeFrameRead();
            Assert.Equal(1, hides);
        }
        finally { ScreenAccessWait.HideOwnWindows = null; }
    }

    [Fact]
    public void RestoreBoundIsShorterThanTheDialogTimeout()
    {
        Assert.True(ScreenAccessWait.RestoreAnswerBound <= TimeSpan.FromSeconds(10));
        Assert.True(ScreenAccessWait.RestoreRetryDelay > TimeSpan.Zero);
    }
}
