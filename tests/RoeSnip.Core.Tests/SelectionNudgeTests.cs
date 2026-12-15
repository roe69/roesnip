using RoeSnip.Core.Capture;
using RoeSnip.Core.Overlay;
using Xunit;
using D = RoeSnip.Core.Overlay.SelectionNudge.Direction;

namespace RoeSnip.Core.Tests;

public class SelectionNudgeTests
{
    private static readonly RectPhysical Sel = new(100, 200, 300, 260);

    [Theory]
    [InlineData(D.Left, false, 99, 200, 299, 260)]
    [InlineData(D.Right, false, 101, 200, 301, 260)]
    [InlineData(D.Up, false, 100, 199, 300, 259)]
    [InlineData(D.Down, false, 100, 201, 300, 261)]
    [InlineData(D.Left, true, 90, 200, 290, 260)]
    [InlineData(D.Down, true, 100, 210, 300, 270)]
    public void MoveShiftsEveryEdge(D dir, bool shift, int l, int t, int r, int b) =>
        Assert.Equal(new RectPhysical(l, t, r, b), SelectionNudge.Apply(Sel, dir, shift, resize: false));

    [Theory]
    [InlineData(D.Right, false, 100, 200, 301, 260)]
    [InlineData(D.Left, false, 100, 200, 299, 260)]
    [InlineData(D.Down, true, 100, 200, 300, 270)]
    [InlineData(D.Up, true, 100, 200, 300, 250)]
    public void ResizeMovesOnlyRightAndBottom(D dir, bool shift, int l, int t, int r, int b) =>
        Assert.Equal(new RectPhysical(l, t, r, b), SelectionNudge.Apply(Sel, dir, shift, resize: true));

    [Fact]
    public void ResizeNeverShrinksBelowTwoPixels()
    {
        var tiny = new RectPhysical(10, 10, 13, 13);
        Assert.Equal(new RectPhysical(10, 10, 12, 13), SelectionNudge.Apply(tiny, D.Left, shift: true, resize: true));
        Assert.Equal(new RectPhysical(10, 10, 13, 12), SelectionNudge.Apply(tiny, D.Up, shift: true, resize: true));
    }

    [Fact]
    public void InvertedInputIsNormalizedFirst() =>
        Assert.Equal(new RectPhysical(101, 200, 301, 260),
            SelectionNudge.Apply(new RectPhysical(300, 260, 100, 200), D.Right, shift: false, resize: false));
}
