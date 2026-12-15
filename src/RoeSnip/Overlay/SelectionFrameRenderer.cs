using System.Windows;
using System.Windows.Media;
using RoeSnip.Core.Overlay;

namespace RoeSnip.Overlay;

using Point = System.Windows.Point;
using Color = System.Windows.Media.Color;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using CoreRect = RoeSnip.Core.Capture.RectPhysical;

/// <summary>Draws a Core <see cref="SelectionFrameLayout"/> (physical pixels) in DIPs. Shared by the
/// snip overlay's SelectionAdorner and the recording RegionOutline so both show the same frame.</summary>
internal static class SelectionFrameRenderer
{
    public static Brush BrushOf(uint argb)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        b.Freeze();
        return b;
    }

    private static readonly Brush s_under = BrushOf(SelectionFrame.UnderArgb);
    private static readonly Brush s_dash = BrushOf(SelectionFrame.DashArgb);
    private static readonly Brush s_cornerUnder = BrushOf(SelectionFrame.CornerUnderArgb);
    private static readonly Brush s_corner = BrushOf(SelectionFrame.CornerArgb);

    public static CoreRect ToCore(RoeSnip.Capture.RectPhysical r) => new(r.Left, r.Top, r.Right, r.Bottom);

    public static void Draw(DrawingContext dc, SelectionFrameLayout f, double scaleX, double scaleY)
    {
        double sx = scaleX > 0 ? scaleX : 1.0;
        double sy = scaleY > 0 ? scaleY : 1.0;
        Rect Dip(CoreRect r) => new(r.Left / sx, r.Top / sy, r.Width / sx, r.Height / sy);

        foreach (var line in f.Lines)
        {
            dc.DrawRectangle(s_under, null, Dip(line.Strip));
        }

        // Dash lengths are in units of the pen thickness (one line width).
        double dash = (double)f.DashPx / f.LinePx;
        var hPen = DashPen(f.LinePx / sy, dash);
        var vPen = DashPen(f.LinePx / sx, dash);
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

    private static Pen DashPen(double thickness, double dash)
    {
        var pen = new Pen(s_dash, thickness)
        {
            StartLineCap = PenLineCap.Flat,
            EndLineCap = PenLineCap.Flat,
            DashCap = PenLineCap.Flat,
            DashStyle = new DashStyle(new[] { dash, dash }, 0),
        };
        pen.Freeze();
        return pen;
    }
}
