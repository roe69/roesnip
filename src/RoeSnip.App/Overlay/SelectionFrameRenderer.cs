using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using RoeSnip.Core.Capture;
using RoeSnip.Core.Overlay;

namespace RoeSnip.App.Overlay;

/// <summary>Draws a <see cref="SelectionFrameLayout"/> (physical pixels) in DIPs. Shared by the snip
/// overlay's SelectionAdorner and the recording RegionOutline so both show the same frame.</summary>
internal static class SelectionFrameRenderer
{
    public static IBrush Brush(uint argb) => new ImmutableSolidColorBrush(argb);

    private static readonly IBrush s_under = Brush(SelectionFrame.UnderArgb);
    private static readonly IBrush s_dash = Brush(SelectionFrame.DashArgb);
    private static readonly IBrush s_cornerUnder = Brush(SelectionFrame.CornerUnderArgb);
    private static readonly IBrush s_corner = Brush(SelectionFrame.CornerArgb);

    // Pens depend only on the layout's line/dash size and the scale; rebuilt when those change.
    private static (int, int, double, double) s_penKey;
    private static Pen? s_hPen, s_vPen;

    public static void Draw(DrawingContext dc, SelectionFrameLayout f, double scaleX, double scaleY)
    {
        double sx = scaleX > 0 ? scaleX : 1.0;
        double sy = scaleY > 0 ? scaleY : 1.0;
        Rect Dip(RectPhysical r) => new(r.Left / sx, r.Top / sy, r.Width / sx, r.Height / sy);

        foreach (var line in f.Lines)
        {
            dc.DrawRectangle(s_under, null, Dip(line.Strip));
        }

        // Dash lengths are in units of the pen thickness (one line width).
        double dash = (double)f.DashPx / f.LinePx;
        var key = (f.LinePx, f.DashPx, sx, sy);
        if (s_penKey != key)
        {
            s_hPen = new Pen(s_dash, f.LinePx / sy, new DashStyle(new[] { dash, dash }, 0)) { LineCap = PenLineCap.Flat };
            s_vPen = new Pen(s_dash, f.LinePx / sx, new DashStyle(new[] { dash, dash }, 0)) { LineCap = PenLineCap.Flat };
            s_penKey = key;
        }
        var hPen = s_hPen!;
        var vPen = s_vPen!;
        foreach (var line in f.Lines)
        {
            var r = Dip(line.Strip);
            if (line.Horizontal)
            {
                double y = r.Top + r.Height / 2;
                dc.DrawLine(hPen, new Point(r.Left, y), new Point(r.Right, y));
            }
            else
            {
                double x = r.Left + r.Width / 2;
                dc.DrawLine(vPen, new Point(x, r.Top), new Point(x, r.Bottom));
            }
        }

        foreach (var r in f.CornerUnder)
        {
            dc.DrawRectangle(s_cornerUnder, null, Dip(r));
        }
        foreach (var r in f.Corner)
        {
            dc.DrawRectangle(s_corner, null, Dip(r));
        }
    }
}
