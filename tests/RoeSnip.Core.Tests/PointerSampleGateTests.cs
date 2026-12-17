using RoeSnip.Core.Overlay;
using Xunit;

namespace RoeSnip.Core.Tests;

public class PointerSampleGateTests
{
    [Fact]
    public void FirstSample_Moves()
    {
        Assert.True(new PointerSampleGate().Moved(5, 6));
    }

    [Fact]
    public void SamePositionAsEvent_IsSkipped()
    {
        var gate = new PointerSampleGate();
        gate.Note(10, 20);
        Assert.False(gate.Moved(10, 20));
        Assert.True(gate.Moved(11, 20));
        Assert.False(gate.Moved(11, 20));
    }

    [Fact]
    public void Reset_ForgetsPosition()
    {
        var gate = new PointerSampleGate();
        gate.Note(1, 1);
        gate.Reset();
        Assert.True(gate.Moved(1, 1));
    }
}
