using System.Collections.Generic;
using System.Linq;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Overlay;
using Xunit;

namespace RoeSnip.Core.Tests;

public class SelectionFrameTests
{
    private static readonly RectPhysical Sel = new(100, 100, 500, 400);

    private static IEnumerable<RectPhysical> AllRects(SelectionFrameLayout f) =>
        f.Lines.Select(l => l.Strip).Concat(f.CornerUnder).Concat(f.Corner);

    private static bool Intersects(RectPhysical a, RectPhysical b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    private static bool Inside(RectPhysical inner, RectPhysical outer) =>
        inner.Left >= outer.Left && inner.Top >= outer.Top && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [InlineData(3.0)]
    [InlineData(3.5)]
    public void WithoutRoom_NothingTouchesTheSelectedPixels(double scale)
    {
        var f = SelectionFrame.Compute(Sel, scale);
        Assert.All(AllRects(f), r => Assert.False(Intersects(r, Sel), $"{r} overlaps {Sel}"));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [InlineData(3.5)]
    public void OutlineBand_HoldsTheWholeFrame(double scale)
    {
        int band = SelectionFrame.BandPx(scale);
        var outer = new RectPhysical(Sel.Left - band, Sel.Top - band, Sel.Right + band, Sel.Bottom + band);
        var f = SelectionFrame.Compute(Sel, scale);
        Assert.All(AllRects(f), r => Assert.True(Inside(r, outer), $"{r} leaves the band"));
        Assert.True(band >= SelectionFrame.MinBandPx);
    }

    [Fact]
    public void ScaleOne_MatchesTheSnipLook()
    {
        var f = SelectionFrame.Compute(Sel, 1.0);
        Assert.Equal(1, f.LinePx);
        Assert.Equal(3, f.DashPx);
        Assert.Contains(new FrameLine(new RectPhysical(99, 99, 501, 100), true), f.Lines);
        Assert.Contains(new FrameLine(new RectPhysical(99, 100, 100, 400), false), f.Lines);
        // Top-left bracket: 2 px thick, 13 px along the edge, starting at the outer corner.
        Assert.Contains(new RectPhysical(98, 98, 113, 100), f.Corner);
        Assert.Contains(new RectPhysical(98, 100, 100, 113), f.Corner);
        Assert.Equal(8, f.Corner.Count);
        Assert.Equal(8, f.CornerUnder.Count);
    }

    [Fact]
    public void LinesNeverPaintAPixelTwice()
    {
        var strips = SelectionFrame.Compute(Sel, 2.0).Lines.Select(l => l.Strip).ToList();
        for (int i = 0; i < strips.Count; i++)
            for (int j = i + 1; j < strips.Count; j++)
                Assert.False(Intersects(strips[i], strips[j]));
    }

    [Fact]
    public void FlushEdge_FlipsInsideOnlyThere()
    {
        var room = new RectPhysical(0, 0, 1920, 1080);
        var flush = new RectPhysical(0, 100, 400, 400);
        var f = SelectionFrame.Compute(flush, 1.0, SelectionEdges.All, room);
        Assert.All(AllRects(f), r => Assert.True(Inside(r, room)));
        Assert.Contains(new FrameLine(new RectPhysical(0, 100, 1, 400), false), f.Lines);
        Assert.Contains(new FrameLine(new RectPhysical(400, 100, 401, 400), false), f.Lines);
    }

    [Fact]
    public void ClippedEdges_AreNotDrawn()
    {
        var f = SelectionFrame.Compute(Sel, 1.0, SelectionEdges.Top | SelectionEdges.Bottom);
        Assert.All(f.Lines, l => Assert.True(l.Horizontal));
        Assert.Empty(f.Corner);
    }

    [Fact]
    public void TinySelection_HasNoBrackets()
    {
        var f = SelectionFrame.Compute(new RectPhysical(10, 10, 12, 12), 1.0);
        Assert.Empty(f.Corner);
        Assert.Equal(4, f.Lines.Count);
    }
}
