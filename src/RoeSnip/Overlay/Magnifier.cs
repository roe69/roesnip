using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RoeSnip.Capture;
using RoeSnip.Imaging;

namespace RoeSnip.Overlay;

// RoeSnip.csproj enables both UseWPF and UseWindowsForms, so System.Windows.Forms/System.Drawing
// are in scope alongside System.Windows/System.Windows.Media - alias the colliding names to WPF's.
// (Declared after the namespace line - see AnnotationLayer.cs for why: RoeSnip.Color, a sibling
// WP-A namespace, would otherwise shadow an outer-scope alias for "Color".)
using Point = System.Windows.Point;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using FontFamily = System.Windows.Media.FontFamily;
// Not a WinForms/System.Drawing collision - FrameworkElement itself declares an instance
// FlowDirection property, which shadows the enum type name "FlowDirection" inside any method of a
// class deriving from it (Magnifier here). Alias to a distinct name to avoid CS0176.
using FlowDir = System.Windows.FlowDirection;

/// <summary>Zoom loupe near the cursor with hex/RGB (sampled from the tone-mapped preview - what
/// the user "sees") and a nits readout (sampled from the raw FP16 CapturedFrame via
/// <see cref="CapturedFrame.ReadPixelNits"/>) - RoeSnip's signature feature: it can reveal an HDR
/// highlight even when the hex value reads as plain white. Click anywhere on the loupe widget to
/// copy the current hex string to the clipboard as plain text.</summary>
public sealed class Magnifier : FrameworkElement
{
    private const double LoupeDip = 154.0;       // fixed on-screen loupe size (the historical 11 x 14 DIP footprint)
    private const double WidgetMarginDip = 24.0; // offset from the cursor, in DIPs

    /// <summary>Clamp range for <see cref="SampleRadius"/>: 1 => 3x3 source pixels at ~51 DIPs
    /// each (tightest zoom), 15 => 31x31 at ~5 DIPs each (widest context; also keeps the
    /// per-render swatch count sane - the loupe redraws every mouse move). 5 (11x11) is the
    /// historical fixed sampling and remains the settings default.</summary>
    public const int MinSampleRadius = 1;
    public const int MaxSampleRadius = 15;

    private int _sampleRadius = MaxSampleRadius;

    /// <summary>How many source pixels the loupe shows: a (2r+1)x(2r+1) block around the cursor,
    /// rendered inside the FIXED-size loupe (the widget never changes size - the per-pixel swatch
    /// size scales instead, so a smaller radius means fewer, bigger pixels: zoomed in).
    /// Wheel-adjustable per session (OverlayWindow's wheel handler); every session opens at
    /// <see cref="MaxSampleRadius"/> (widest, normal pointer speed).</summary>
    public int SampleRadius
    {
        get => _sampleRadius;
        set
        {
            int clamped = Math.Clamp(value, MinSampleRadius, MaxSampleRadius);
            if (clamped != _sampleRadius)
            {
                _sampleRadius = clamped;
                InvalidateVisual();
            }
        }
    }

    private SdrImage? _preview;
    private CapturedFrame? _frame;
    private int _sampleX = -1, _sampleY = -1;
    private Point _cursorDip;

    public double DeviceScaleX { get; set; } = 1.0;
    public double DeviceScaleY { get; set; } = 1.0;

    /// <summary>Which value lines the loupe shows below the pixel grid - the same ordered
    /// ColorFormats list the ColorPickerWindow's gear popover manages, so configuring the formats
    /// once configures both readouts. Set from OverlayWindow.AssignSessionFields; the widget
    /// sizes itself to exactly the enabled lines.</summary>
    public RoeSnipSettings Formats { get; set; } = RoeSnipSettings.Default;

    /// <summary>When false the loupe shows ONLY the zoomed pixel grid, with no colour-value lines
    /// below it - used by the blur/pixelate tool, which wants the same precise-placement loupe as
    /// the initial selection but no colour readout (there is no colour being picked). The widget
    /// then hugs just the grid.</summary>
    public bool ShowColorReadout { get; set; } = true;

    // The enabled subset of Formats' color-format list, derived lazily and cached by settings
    // reference - OnRender runs per mouse move, so it must not re-run the catalog merge each time.
    private RoeSnipSettings? _activeFormatsSource;
    private List<ColorFormatEntry> _activeFormats = new();

    private List<ColorFormatEntry> ActiveFormats
    {
        get
        {
            if (!ReferenceEquals(_activeFormatsSource, Formats))
            {
                _activeFormatsSource = Formats;
                _activeFormats = ColorFormatCatalog.EffectiveFormats(Formats)
                    .FindAll(e => e.Enabled && e.InLoupe);
            }
            return _activeFormats;
        }
    }

    public string CurrentHex { get; private set; } = string.Empty;

    /// <summary>The candidate crop rectangle currently being dragged, in physical pixels - the same
    /// value <see cref="SelectionAdorner.SelectionPx"/> gets, mirrored here by every
    /// <c>SetSelection</c> call site (see OverlayWindow.xaml.cs) so the loupe can draw the same edge
    /// while zoomed in. Null means "no candidate selection to preview" (nothing extra is drawn even
    /// if <see cref="ShowSelectionPreview"/> is true). Plain auto-property: no <c>InvalidateVisual</c>
    /// call needed in the setter because every mouse-move that can change this value also calls
    /// <see cref="Update"/> in the same handler, which already invalidates.</summary>
    public RectPhysical? SelectionPx { get; set; }

    /// <summary>Whether <see cref="SelectionPx"/> should currently be drawn as a border inside the
    /// loupe. Deliberately a separate flag from "is <see cref="SelectionPx"/> non-null" - the caller
    /// (OverlayWindow's mouse-move handler) sets this to true only during a live
    /// <c>DragMode.NewSelection</c> drag past the click-threshold, so a stale rect left over from a
    /// previous selection is never drawn during the pending-click phase, a Move/Resize drag (where
    /// the whole magnifier is separately hidden), or blur/pixelate region placement (where
    /// <see cref="SelectionPx"/> holds the unrelated, already-confirmed crop rect, not the region
    /// being placed). See docs/architecture.md "Overlay" for the full state table this implements.
    /// Same no-InvalidateVisual reasoning as <see cref="SelectionPx"/> applies.</summary>
    public bool ShowSelectionPreview { get; set; }

    private bool HasSample => _sampleX >= 0 && _sampleY >= 0 && _preview is not null && _frame is not null;

    public Magnifier()
    {
        IsHitTestVisible = true; // click-to-copy the hex readout
        // The loupe grid is one small bitmap scaled up: keep its pixels hard-edged.
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
    }

    /// <summary>Updates the sample point. <paramref name="cursorDip"/> is the mouse position in
    /// this window's DIPs (used only to position the loupe widget on screen);
    /// <paramref name="cursorPx"/> is the same point already converted to physical pixels (used
    /// for the actual sampling, per the mixed-DPI contract - DIPs never cross into sampling math).</summary>
    public void Update(SdrImage preview, CapturedFrame frame, Point cursorDip, Point cursorPx)
    {
        _preview = preview;
        _frame = frame;
        _cursorDip = cursorDip;
        _sampleX = Math.Clamp((int)cursorPx.X, 0, preview.Width - 1);
        _sampleY = Math.Clamp((int)cursorPx.Y, 0, preview.Height - 1);
        InvalidateVisual();
    }

    public void Hide()
    {
        _preview = null;
        _frame = null;
        _sampleX = _sampleY = -1;
        CurrentHex = string.Empty;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!HasSample)
        {
            CurrentHex = string.Empty;
            return;
        }

        var preview = _preview!;
        var frame = _frame!;
        int cx = _sampleX, cy = _sampleY;

        var (r, g, b) = ReadPreviewPixel(preview, cx, cy);
        double nits = frame.ReadPixelNits(
            Math.Clamp(cx, 0, frame.Width - 1),
            Math.Clamp(cy, 0, frame.Height - 1));
        CurrentHex = string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");

        // Value lines below the pixel grid - the loupe-enabled subset of the same ordered,
        // user-managed format list the ColorPickerWindow shows (see ActiveFormats), each expanded
        // by ColorFormatTemplate. ONE consistent style for every line (same face, size, and
        // color); the single deliberate exception is a STATE signal, not a styling one: a
        // nits-bearing line turns amber when the pixel is brighter than a typical SDR white.
        var mono = new FontFamily("Consolas");
        var lineFace = new Typeface(mono, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        const double LineFontSize = 12.0;

        bool isHighlight = nits > 250.0;
        var amber = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F));
        var lines = new List<FormattedText>();
        if (ShowColorReadout)
        {
            foreach (var entry in ActiveFormats)
            {
                string value = ColorFormatTemplate.Format(entry.Format, r, g, b, nits);
                bool isNitsLine = entry.Format.Contains("%Nt", StringComparison.Ordinal);
                lines.Add(new FormattedText(
                    value, CultureInfo.InvariantCulture, FlowDir.LeftToRight, lineFace, LineFontSize,
                    isNitsLine && isHighlight ? amber : Brushes.White, 1.0));
            }
        }

        // Fixed-footprint loupe: the pixel grid never resizes with zoom - the per-pixel swatch
        // size is derived from how many pixels have to fit, so wheel-zooming only changes
        // magnification. The widget's total size hugs exactly the enabled value lines (compact:
        // no reserved space for hidden formats), growing wider only if a long line (cmyk) needs it.
        double loupeSize = LoupeDip;
        double swatchDip = LoupeDip / (_sampleRadius * 2 + 1);

        const double PadDip = 6.0, LineGapDip = 2.0;
        double textHeight = 0;
        double maxLineWidth = 0;
        foreach (var line in lines)
        {
            textHeight += line.Height + LineGapDip;
            maxLineWidth = Math.Max(maxLineWidth, line.Width);
        }
        double widgetWidth = Math.Max(loupeSize + PadDip * 2, maxLineWidth + PadDip * 2 + 4);
        double widgetHeight = PadDip + loupeSize + (textHeight > 0 ? 5.0 + textHeight : 0) + PadDip;

        double x = _cursorDip.X + WidgetMarginDip;
        double y = _cursorDip.Y + WidgetMarginDip;
        if (ActualWidth > 0 && x + widgetWidth > ActualWidth) x = _cursorDip.X - WidgetMarginDip - widgetWidth;
        if (ActualHeight > 0 && y + widgetHeight > ActualHeight) y = _cursorDip.Y - WidgetMarginDip - widgetHeight;
        x = Math.Max(0, x);
        y = Math.Max(0, y);

        var widgetRect = new Rect(x, y, widgetWidth, widgetHeight);
        dc.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromArgb(0xEC, 0x14, 0x14, 0x16)),
            new Pen(Brushes.DimGray, 1.0),
            widgetRect, 6.0, 6.0);

        // Pixelated loupe: the sampled block as one small bitmap scaled up nearest-neighbour. One
        // draw per pointer move; a rectangle + brush per pixel (961 at radius 15) made drags lag.
        double loupeLeft = x + (widgetWidth - loupeSize) / 2;
        double loupeTop = y + PadDip;
        dc.DrawImage(BuildSampleGrid(preview, cx, cy, _sampleRadius),
            new Rect(loupeLeft, loupeTop, loupeSize, loupeSize));

        // Selection-border preview: while dragging out a new crop selection, show the SAME edge
        // the real on-screen SelectionAdorner draws, mapped into the loupe's zoomed space, so an
        // edge can be aligned to the exact pixel. Must render AFTER the swatch grid (an occluding
        // border reads better on top of flat color) but BEFORE the crosshair block below, which is
        // the pixel-precision indicator and must stay the topmost/last-drawn element always.
        if (ShowSelectionPreview && SelectionPx is { } selectionPx)
        {
            var mapped = MapSelectionToLoupeRect(selectionPx, cx, cy, _sampleRadius, loupeLeft, loupeTop, swatchDip);
            var loupeClip = new Rect(loupeLeft, loupeTop, loupeSize, loupeSize);
            dc.PushClip(new RectangleGeometry(loupeClip));
            dc.DrawRectangle(null, SelectionAdorner.BorderUnderPen, mapped);
            dc.DrawRectangle(null, SelectionAdorner.BorderDashPen, mapped);
            dc.Pop();
        }

        // Crosshair over the center (sampled) pixel: a white ring nested inside a black ring, so
        // it reads against ANY background - a lone white ring vanished on white pixels (and a
        // lone black one would vanish on black), but one of the two always contrasts.
        double centerX = loupeLeft + loupeSize / 2;
        double centerY = loupeTop + loupeSize / 2;
        var crossRect = new Rect(centerX - swatchDip / 2, centerY - swatchDip / 2, swatchDip, swatchDip);
        dc.DrawRectangle(null, new Pen(Brushes.Black, 1.0), Rect.Inflate(crossRect, 1.0, 1.0));
        dc.DrawRectangle(null, new Pen(Brushes.White, 1.0), crossRect);

        double textX = x + PadDip + 2;
        double textY = loupeTop + loupeSize + 5.0;
        foreach (var line in lines)
        {
            dc.DrawText(line, new Point(textX, textY));
            textY += line.Height + LineGapDip;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!string.IsNullOrEmpty(CurrentHex))
        {
            TryCopyHexToClipboard();
            e.Handled = true;
        }
    }

    private void TryCopyHexToClipboard()
    {
        try
        {
            System.Windows.Clipboard.SetText(CurrentHex);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // The clipboard can be transiently locked by another process; click-to-copy is a
            // convenience, not part of the critical Copy/Save path - swallow and let the user retry.
        }
    }

    /// <summary>Maps a physical-pixel selection rectangle into the loupe's own on-screen DIP square,
    /// using the exact same per-axis affine the swatch grid uses (<c>swatchX</c>/<c>swatchY</c> in
    /// <see cref="OnRender"/>): each source pixel coordinate is offset by <paramref name="sampleRadius"/>
    /// pixels relative to the sampled center (<paramref name="centerX"/>/<paramref name="centerY"/>),
    /// then scaled by <paramref name="swatchDip"/> and placed at <paramref name="loupeLeft"/>/
    /// <paramref name="loupeTop"/>. Pulled out as a pure static function (no <c>this</c>, no WPF
    /// rendering) so the mapping arithmetic is unit-testable without a live FrameworkElement/
    /// DrawingContext. <paramref name="selection"/> is normalized first since <c>RectPhysical.Right</c>/
    /// <c>Bottom</c> are one-past-last-pixel boundaries (see <see cref="RectPhysical"/>'s own doc
    /// comment) and this formula relies on Left &lt;= Right, Top &lt;= Bottom to produce a
    /// non-inverted <see cref="Rect"/>. Callers are expected to clip the result to the loupe's own
    /// square themselves (see the <c>PushClip</c> call in <see cref="OnRender"/>) - off-loupe edges
    /// are not bounds-checked here.</summary>
    public static Rect MapSelectionToLoupeRect(
        RectPhysical selection, int centerX, int centerY, int sampleRadius,
        double loupeLeft, double loupeTop, double swatchDip)
    {
        var n = selection.Normalized();
        double left = loupeLeft + (n.Left - centerX + sampleRadius) * swatchDip;
        double top = loupeTop + (n.Top - centerY + sampleRadius) * swatchDip;
        double right = loupeLeft + (n.Right - centerX + sampleRadius) * swatchDip;
        double bottom = loupeTop + (n.Bottom - centerY + sampleRadius) * swatchDip;
        return new Rect(new Point(left, top), new Point(right, bottom));
    }

    /// <summary>The (2r+1)^2 block around (cx, cy) as a BGR32 bitmap, edges clamped.</summary>
    private static BitmapSource BuildSampleGrid(SdrImage preview, int cx, int cy, int radius)
    {
        int side = radius * 2 + 1;
        var pixels = new byte[side * side * 4];
        var src = preview.Pixels;
        for (int dy = -radius; dy <= radius; dy++)
        {
            int sy = Math.Clamp(cy + dy, 0, preview.Height - 1);
            for (int dx = -radius; dx <= radius; dx++)
            {
                int sx = Math.Clamp(cx + dx, 0, preview.Width - 1);
                int s = sy * preview.Stride + sx * 4;
                int d = ((dy + radius) * side + dx + radius) * 4;
                pixels[d] = src[s];
                pixels[d + 1] = src[s + 1];
                pixels[d + 2] = src[s + 2];
                pixels[d + 3] = 0xFF;
            }
        }
        var bitmap = BitmapSource.Create(side, side, 96, 96, PixelFormats.Bgr32, null, pixels, side * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static (byte R, byte G, byte B) ReadPreviewPixel(SdrImage preview, int x, int y)
    {
        int o = y * preview.Stride + x * 4;
        var pixels = preview.Pixels;
        return (pixels[o + 2], pixels[o + 1], pixels[o + 0]); // BGRA8 -> R,G,B
    }
}
