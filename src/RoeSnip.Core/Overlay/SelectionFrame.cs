using System;
using System.Collections.Generic;
using RoeSnip.Core.Capture;

namespace RoeSnip.Core.Overlay;

/// <summary>One edge line of the frame: a solid under-strip with the dashes drawn along its centre.</summary>
public readonly record struct FrameLine(RectPhysical Strip, bool Horizontal);

/// <summary>A frame in physical pixels of the drawing surface. Draw order: every line's under-strip,
/// every line's dashes, <see cref="CornerUnder"/>, then <see cref="Corner"/>.</summary>
public sealed record SelectionFrameLayout(
    int LinePx,
    int DashPx,
    IReadOnlyList<FrameLine> Lines,
    IReadOnlyList<RectPhysical> CornerUnder,
    IReadOnlyList<RectPhysical> Corner);

/// <summary>The selection frame both the snip overlay and the recording outline draw (WPF and
/// Avalonia), so the two cannot drift: a dark under-line with light dashes and corner brackets,
/// laid OUTSIDE the selected pixels (a recording cannot exclude the outline window on Linux, and
/// WPF's outline is not capture-excluded either). An edge flush with the drawing surface's edge
/// (snip overlay only, where there is no room outside) is drawn inside instead. All geometry is
/// whole physical pixels, so it renders crisp at any scale.</summary>
public static class SelectionFrame
{
    public const uint UnderArgb = 0xB0000000;
    public const uint DashArgb = 0xFFDCDCE0;
    public const uint CornerUnderArgb = 0xC0000000;
    public const uint CornerArgb = 0xFFF5F5F8;
    public const uint BadgeBackgroundArgb = 0xD0101012;

    /// <summary>Recording outline, Shift/Ctrl held in Setup: the visible "move mode" tint.</summary>
    public const uint MoveTintArgb = 0x12FFFFFF;
    /// <summary>Recording outline hit fill (band, and the inner while Shift/Ctrl is held during a
    /// take): alpha 1 is enough for a Windows layered window and imperceptible in a recording.</summary>
    public const uint HitFillArgb = 0x01FFFFFF;
    /// <summary>macOS hit fill: the window server passes clicks through (near-)transparent pixels.</summary>
    public const uint MacHitFillArgb = 0x08FFFFFF;

    public const double LineDip = 1.0;
    public const double DashDip = 3.0;
    public const double CornerDip = 2.0;
    public const double CornerUnderDip = 3.0;
    public const double CornerArmDip = 13.0;

    /// <summary>Recording outline grab band, physical pixels, before scaling up for the frame.</summary>
    public const int MinBandPx = 8;

    public static int Px(double dip, double scale)
    {
        double s = scale > 0 ? scale : 1.0;
        return Math.Max(1, (int)Math.Round(dip * s, MidpointRounding.AwayFromZero));
    }

    public static int LinePx(double scale) => Px(LineDip, scale);
    public static int CornerPx(double scale) => Px(CornerDip, scale);
    public static int CornerUnderPx(double scale) => Math.Max(CornerPx(scale) + 1, Px(CornerUnderDip, scale));

    /// <summary>Physical pixels the frame reaches outside the selection.</summary>
    public static int OutsetPx(double scale) => Math.Max(LinePx(scale), CornerUnderPx(scale));

    /// <summary>The recording outline's band: the grab zone, and wide enough for the whole frame.</summary>
    public static int BandPx(double scale) => Math.Max(MinBandPx, OutsetPx(scale));

    /// <param name="selection">Selected pixels in the surface's physical-pixel space.</param>
    /// <param name="realEdges">Edges to draw (a spanning slice's monitor clip is not an edge).</param>
    /// <param name="room">The surface bounds; an edge with no room outside for the line is drawn
    /// inside. Null = always outside (the recording outline).</param>
    public static SelectionFrameLayout Compute(RectPhysical selection, double scale,
        SelectionEdges realEdges = SelectionEdges.All, RectPhysical? room = null)
    {
        var s = selection.Normalized();
        int lp = LinePx(scale);
        int cp = CornerPx(scale);
        int up = CornerUnderPx(scale);

        bool leftReal = (realEdges & SelectionEdges.Left) != 0;
        bool topReal = (realEdges & SelectionEdges.Top) != 0;
        bool rightReal = (realEdges & SelectionEdges.Right) != 0;
        bool bottomReal = (realEdges & SelectionEdges.Bottom) != 0;

        bool oL = room is not { } r1 || s.Left - lp >= r1.Left;
        bool oT = room is not { } r2 || s.Top - lp >= r2.Top;
        bool oR = room is not { } r3 || s.Right + lp <= r3.Right;
        bool oB = room is not { } r4 || s.Bottom + lp <= r4.Bottom;

        var lines = new List<FrameLine>(4);
        int hx0 = s.Left - (leftReal && oL ? lp : 0);
        int hx1 = s.Right + (rightReal && oR ? lp : 0);
        if (topReal)
        {
            var (y0, y1) = Near(s.Top, lp, oT);
            lines.Add(new FrameLine(new RectPhysical(hx0, y0, hx1, y1), true));
        }
        if (bottomReal)
        {
            var (y0, y1) = Far(s.Bottom, lp, oB);
            lines.Add(new FrameLine(new RectPhysical(hx0, y0, hx1, y1), true));
        }
        // Vertical lines stop where the horizontal ones start, so no pixel is painted twice.
        int vy0 = topReal ? (oT ? s.Top : s.Top + lp) : s.Top;
        int vy1 = bottomReal ? (oB ? s.Bottom : s.Bottom - lp) : s.Bottom;
        if (leftReal && vy1 > vy0)
        {
            var (x0, x1) = Near(s.Left, lp, oL);
            lines.Add(new FrameLine(new RectPhysical(x0, vy0, x1, vy1), false));
        }
        if (rightReal && vy1 > vy0)
        {
            var (x0, x1) = Far(s.Right, lp, oR);
            lines.Add(new FrameLine(new RectPhysical(x0, vy0, x1, vy1), false));
        }

        var cornerUnder = new List<RectPhysical>(8);
        var corner = new List<RectPhysical>(8);
        int arm = Math.Min(Px(CornerArmDip, scale), Math.Min(s.Width, s.Height) / 2);
        if (arm > lp)
        {
            // The under layer's arms run (up - cp) further so the dark edge also caps the arm ends.
            AddCorners(cornerUnder, s, up, arm + (up - cp), realEdges, oL, oT, oR, oB);
            AddCorners(corner, s, cp, arm, realEdges, oL, oT, oR, oB);
        }

        return new SelectionFrameLayout(lp, Px(DashDip, scale), lines, cornerUnder, corner);
    }

    // Strip of thickness t at a left/top edge: outside = before the edge, inside = after it.
    private static (int Lo, int Hi) Near(int edge, int t, bool outside) => outside ? (edge - t, edge) : (edge, edge + t);

    // Strip of thickness t at a right/bottom edge (edge is exclusive).
    private static (int Lo, int Hi) Far(int edge, int t, bool outside) => outside ? (edge, edge + t) : (edge - t, edge);

    private static void AddCorners(List<RectPhysical> into, RectPhysical s, int t, int arm,
        SelectionEdges real, bool oL, bool oT, bool oR, bool oB)
    {
        var left = Near(s.Left, t, oL);
        var top = Near(s.Top, t, oT);
        var right = Far(s.Right, t, oR);
        var bottom = Far(s.Bottom, t, oB);

        // Horizontal arms own the corner square; vertical arms start past it.
        int vTop = oT ? s.Top : top.Hi;
        int vBottom = oB ? s.Bottom : bottom.Lo;

        if (Has(real, SelectionEdges.Left | SelectionEdges.Top))
        {
            into.Add(new RectPhysical(left.Lo, top.Lo, s.Left + arm, top.Hi));
            into.Add(new RectPhysical(left.Lo, vTop, left.Hi, s.Top + arm));
        }
        if (Has(real, SelectionEdges.Right | SelectionEdges.Top))
        {
            into.Add(new RectPhysical(s.Right - arm, top.Lo, right.Hi, top.Hi));
            into.Add(new RectPhysical(right.Lo, vTop, right.Hi, s.Top + arm));
        }
        if (Has(real, SelectionEdges.Right | SelectionEdges.Bottom))
        {
            into.Add(new RectPhysical(s.Right - arm, bottom.Lo, right.Hi, bottom.Hi));
            into.Add(new RectPhysical(right.Lo, s.Bottom - arm, right.Hi, vBottom));
        }
        if (Has(real, SelectionEdges.Left | SelectionEdges.Bottom))
        {
            into.Add(new RectPhysical(left.Lo, bottom.Lo, s.Left + arm, bottom.Hi));
            into.Add(new RectPhysical(left.Lo, s.Bottom - arm, left.Hi, vBottom));
        }
    }

    private static bool Has(SelectionEdges real, SelectionEdges both) => (real & both) == both;
}
